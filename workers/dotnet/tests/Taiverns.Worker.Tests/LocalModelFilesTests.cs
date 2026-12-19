using System.Security.Cryptography;
using System.Text;

namespace Taiverns.Worker.Tests;

public sealed class LocalModelFilesTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("taiverns-local-models-");

    public void Dispose() => root.Delete(recursive: true);

    private DirectoryInfo Models => root.CreateSubdirectory("models");

    private FileInfo Index => new(Path.Combine(root.FullName, "worker", "local-models.json"));

    private FileInfo Put(string path, string text)
    {
        var file = new FileInfo(Path.Combine(Models.FullName, path));
        file.Directory!.Create();
        File.WriteAllText(file.FullName, text);
        file.Refresh();
        return file;
    }

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Folders looked through for model files, and how many files they hashed.</summary>
    private (LocalModelFiles Local, Func<int> Hashed) NewLocal()
    {
        var hashed = 0;
        return (new LocalModelFiles([Models], Index, (_, _) => hashed++), () => hashed);
    }

    [Fact]
    public async Task A_file_is_found_by_its_hash_anywhere_in_the_folders()
    {
        var text = "the weights of a model";
        var file = Put(Path.Combine("diffusion_models", "my-image-model.safetensors"), text);
        Put("another-model.safetensors", "the weights of another");
        var (local, _) = NewLocal();

        var found = await local.FindAsync(Sha256(text), file.Length, CancellationToken.None);

        Assert.Equal(file.FullName, found?.FullName);
        Assert.Contains(Sha256(text), local.Known());
    }

    [Fact]
    public async Task A_file_is_hashed_once_even_by_another_peon_process()
    {
        var text = "the weights of a model";
        var file = Put("my-image-model.safetensors", text);
        var (first, firstHashed) = NewLocal();
        await first.FindAsync(Sha256(text), file.Length, CancellationToken.None);

        var (second, secondHashed) = NewLocal();
        var found = await second.FindAsync(Sha256(text), file.Length, CancellationToken.None);

        Assert.Equal(1, firstHashed());
        Assert.Equal(0, secondHashed());
        Assert.Equal(file.FullName, found?.FullName);
    }

    [Fact]
    public async Task A_file_that_changed_is_hashed_again()
    {
        var (before, after) = ("the weights of a model", "the weights of a modem");
        var file = Put("my-image-model.safetensors", before);
        var (local, hashed) = NewLocal();
        await local.FindAsync(Sha256(before), file.Length, CancellationToken.None);

        File.WriteAllText(file.FullName, after);
        file.LastWriteTimeUtc = file.LastWriteTimeUtc.AddMinutes(1);

        Assert.Null(await local.FindAsync(Sha256(before), file.Length, CancellationToken.None));
        Assert.Equal(2, hashed());
        Assert.DoesNotContain(Sha256(before), local.Known());
        Assert.Equal(file.FullName, (await local.FindAsync(Sha256(after), file.Length, CancellationToken.None))?.FullName);
        Assert.Equal(2, hashed());
    }

    [Fact]
    public async Task Only_files_of_the_size_asked_are_hashed()
    {
        Put("small.safetensors", "small");
        Put("bigger.safetensors", "a bigger file");
        var (local, hashed) = NewLocal();

        Assert.Null(await local.FindAsync(Sha256("not here"), 1_000_000, CancellationToken.None));
        Assert.Equal(0, hashed());
    }

    [Fact]
    public async Task The_cache_uses_a_file_of_the_machines_own_never_downloading_or_evicting_it()
    {
        var text = "the weights of a model";
        var file = Put("my-image-model.safetensors", text);
        var other = "the weights of another model";
        var server = FakeServer.Files(new Dictionary<string, byte[]> { ["/other"] = Encoding.UTF8.GetBytes(other) });
        var http = new HttpClient(server);
        var cache = new ModelCache(root.CreateSubdirectory("cache"), budgetBytes: Encoding.UTF8.GetByteCount(other), local: NewLocal().Local);
        HttpRequestMessage Get(string path) => new(HttpMethod.Get, new Uri(new Uri("https://models.example/"), path));
        var downloads = 0;

        var (found, downloaded) = await cache.EnsureAsync(Sha256(text), file.Length, () => Get("never"), http, new HashSet<string>(), CancellationToken.None, downloading: () => downloads++);
        await cache.EnsureAsync(Sha256(other), Encoding.UTF8.GetByteCount(other), () => Get("other"), http, new HashSet<string>(), CancellationToken.None, downloading: () => downloads++);

        Assert.Equal(file.FullName, found.FullName);
        Assert.False(downloaded);
        Assert.Equal(1, downloads);
        Assert.Single(server.Requests);
        Assert.True(File.Exists(file.FullName));
        Assert.Equal(Encoding.UTF8.GetByteCount(other), cache.UsedBytes);
        Assert.Equal(new[] { Sha256(text), Sha256(other) }.Order(StringComparer.Ordinal), cache.Files());
    }
}
