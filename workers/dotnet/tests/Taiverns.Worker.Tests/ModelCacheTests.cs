using System.Net;
using System.Security.Cryptography;
using System.Text;
using Taiverns.Client;

namespace Taiverns.Worker.Tests;

/// <summary>Answers requests with a function, and counts them: a server in the test's hands.</summary>
internal sealed class FakeServer(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    /// <summary>What it answers a request with, without counting it.</summary>
    public HttpResponseMessage Answer(HttpRequestMessage request) => answer(request);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(answer(request));
    }

    /// <summary>Serves files by url, whole or from a Range, as a hub or the server would.</summary>
    public static FakeServer Files(IReadOnlyDictionary<string, byte[]> files) => new(request =>
    {
        if (!files.TryGetValue(request.RequestUri!.AbsolutePath, out var bytes)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var from = request.Headers.Range?.Ranges.Single().From ?? 0;
        var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(bytes[(int)from..]) };
        return response;
    });
}

public sealed class ModelCacheTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-cache-");
    private DateTime clock = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public void Dispose() => folder.Delete(recursive: true);

    private ModelCache NewCache(long budget) => new(folder, budget, () => clock = clock.AddMinutes(1));

    private static (string Sha256, byte[] Bytes) File(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return (Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes);
    }

    private static Func<HttpRequestMessage> Get(string path) => () => new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri("https://models.example/"), path));

    [Fact]
    public async Task A_file_is_downloaded_once_and_kept_by_its_hash()
    {
        var (sha256, bytes) = File("the weights of a model");
        var server = FakeServer.Files(new Dictionary<string, byte[]> { ["/weights"] = bytes });
        var cache = NewCache(1000);

        var (first, downloaded) = await cache.EnsureAsync(sha256, bytes.Length, Get("weights"), new HttpClient(server), new HashSet<string>(), CancellationToken.None);
        var (second, again) = await cache.EnsureAsync(sha256, bytes.Length, Get("weights"), new HttpClient(server), new HashSet<string>(), CancellationToken.None);

        Assert.Equal((true, false), (downloaded, again));
        Assert.Equal(first.FullName, second.FullName);
        Assert.Equal(bytes, await System.IO.File.ReadAllBytesAsync(first.FullName));
        Assert.Equal([sha256], cache.Files());
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task The_least_recently_used_files_go_to_make_room_but_never_those_kept()
    {
        var files = new[] { File("model 1 weights"), File("model 2 weights"), File("model 3 weights") };
        var size = files[0].Bytes.Length;
        Assert.All(files, file => Assert.Equal(size, file.Bytes.Length));
        var server = FakeServer.Files(files.ToDictionary(file => $"/{file.Sha256}", file => file.Bytes));
        var http = new HttpClient(server);
        var cache = NewCache(2 * size);
        var none = new HashSet<string>();
        foreach (var (sha256, _) in files[..2]) await cache.EnsureAsync(sha256, size, Get(sha256), http, none, CancellationToken.None);
        cache.Touch(files[0].Sha256);

        await cache.EnsureAsync(files[2].Sha256, size, Get(files[2].Sha256), http, none, CancellationToken.None);
        Assert.Equal(new[] { files[0].Sha256, files[2].Sha256 }.Order(StringComparer.Ordinal), cache.Files());

        var kept = new HashSet<string> { files[0].Sha256, files[2].Sha256 };
        await Assert.ThrowsAsync<CacheFullException>(() => cache.EnsureAsync(files[1].Sha256, size, Get(files[1].Sha256), http, kept, CancellationToken.None));
        Assert.Equal(kept.Order(StringComparer.Ordinal), cache.Files());
        Assert.True(cache.UsedBytes <= cache.BudgetBytes);
    }

    [Fact]
    public async Task A_broken_download_resumes_where_it_stopped()
    {
        var (sha256, bytes) = File("weights that took two tries to come");
        var half = bytes.Length / 2;
        System.IO.File.WriteAllBytes(Path.Combine(folder.FullName, sha256 + ".partial"), bytes[..half]);
        var server = FakeServer.Files(new Dictionary<string, byte[]> { ["/weights"] = bytes });
        var cache = NewCache(1000);

        var (file, _) = await cache.EnsureAsync(sha256, bytes.Length, Get("weights"), new HttpClient(server), new HashSet<string>(), CancellationToken.None);

        Assert.Equal(half, Assert.Single(server.Requests).Headers.Range!.Ranges.Single().From);
        Assert.Equal(bytes, await System.IO.File.ReadAllBytesAsync(file.FullName));
    }

    [Fact]
    public async Task Bytes_that_do_not_have_the_hash_are_thrown_away()
    {
        var (sha256, _) = File("the weights the model names");
        var server = FakeServer.Files(new Dictionary<string, byte[]> { ["/weights"] = Encoding.UTF8.GetBytes("other bytes") });
        var cache = NewCache(1000);

        await Assert.ThrowsAsync<InvalidDataException>(() => cache.EnsureAsync(sha256, 11, Get("weights"), new HttpClient(server), new HashSet<string>(), CancellationToken.None));

        Assert.Empty(cache.Files());
        Assert.Equal(0, cache.UsedBytes);
    }

    [Fact]
    public void Plugin_versions_compare_part_by_part_as_numbers()
    {
        Assert.Equal([1, 0, -1, 0], new[] { Versions.Compare("1.10", "1.9"), Versions.Compare("1.2", "1.2.0"), Versions.Compare("0.9", "1.0"), Versions.Compare("2.0.0", "2.0.0") });
    }
}

public sealed class HuggingFaceTests
{
    [Fact]
    public async Task Reads_hashes_from_the_hubs_metadata_and_hashes_only_a_small_file_kept_in_git()
    {
        var commit = new string('c', 40);
        var weightsSha256 = new string('a', 64);
        var config = "{\"steps\": 30}"u8.ToArray();
        var metadata = $$"""
            { "sha": "{{commit}}", "cardData": { "license": "my-licence" },
              "siblings": [
                { "rfilename": "weights/model.safetensors", "size": 1234, "lfs": { "sha256": "{{weightsSha256}}", "size": 5000000000, "pointerSize": 134 } },
                { "rfilename": "config.json", "size": {{config.Length}} } ] }
            """;
        var server = new FakeServer(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/models/my-org/my-image-model/revision/main" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metadata) },
            var path when path == $"/my-org/my-image-model/resolve/{commit}/config.json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(config) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var hub = new HuggingFace(new HttpClient(server), new Uri("https://hub.example/"));

        var model = await hub.ReadAsync("my-org/my-image-model");
        var files = await hub.FilesAsync(model, new Dictionary<string, string> { ["diffusion"] = "weights/model.safetensors", ["config"] = "config.json" });

        Assert.Equal((commit, "my-licence"), (model.Commit, model.Licence));
        Assert.Equal(new Client.ModelFile("diffusion", weightsSha256, 5000000000, $"https://hub.example/my-org/my-image-model/resolve/{commit}/weights/model.safetensors") { Path = "weights/model.safetensors" }, files[0]);
        Assert.Equal(new Client.ModelFile("config", Convert.ToHexStringLower(SHA256.HashData(config)), config.Length, $"https://hub.example/my-org/my-image-model/resolve/{commit}/config.json") { Path = "config.json" }, files[1]);
        Assert.DoesNotContain(server.Requests, request => request.RequestUri!.AbsolutePath.EndsWith(".safetensors", StringComparison.Ordinal));
    }
}
