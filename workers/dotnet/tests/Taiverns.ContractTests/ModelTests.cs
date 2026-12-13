using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Testing;

namespace Taiverns.ContractTests;

/// <summary>Step 2 of DESIGN.md's plan, end to end: a pool's models by file hash, added through the client, fetched into the worker's cache, and run.</summary>
[Collection(nameof(Server))]
public sealed class ModelTests(Server server) : IAsyncLifetime
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(90));
    private readonly List<IAsyncDisposable> disposables = [];
    private readonly DirectoryInfo files = Directory.CreateTempSubdirectory("taiverns-model-files-");
    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var disposable in disposables) await disposable.DisposeAsync();
        timeout.Dispose();
        files.Delete(recursive: true);
    }

    /// <summary>A user's pool, with the server's bucket as its store for the models' files, and a client of it.</summary>
    private async Task<(User User, string Pool, TaivernsClient Client)> NewPoolAsync(string name)
    {
        var user = await server.NewUserAsync($"{name}'s owner");
        var pool = await user.OpenPoolAsync(name);
        await user.ConnectStoreAsync(pool);
        return (user, pool, await user.NewClientAsync(pool));
    }

    private async Task<RunningWorker> StartAsync(Task<RunningWorker> starting)
    {
        var worker = await starting;
        disposables.Add(worker);
        return worker;
    }

    /// <summary>A fake model file of made-up bytes, different for each name.</summary>
    private FileInfo FakeFile(string name, int size)
    {
        var bytes = new byte[size];
        var seed = Encoding.UTF8.GetBytes(name);
        for (var index = 0; index < size; index++) bytes[index] = (byte)(seed[index % seed.Length] + index / 4096);
        var file = new FileInfo(Path.Combine(files.FullName, name));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    private static string Sha256Of(FileInfo file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file.FullName)));

    private static NewModelVersion ForTestPlugin(string? pluginVersion = null) => new("test", [TestPlugin.Kind], [], pluginVersion);

    [Fact]
    public async Task A_model_of_local_files_goes_up_in_parts_and_the_worker_fetches_it_by_hash()
    {
        var (user, pool, client) = await NewPoolAsync("a model of our own");
        var big = FakeFile("diffusion weights", (int)Server.SingleUploadMaxBytes + 1024 * 1024);
        var small = FakeFile("vae weights", 4096);
        using var peonKey = new TaivernsClient(server.Url, pool, await user.NewKeyAsync("worker", "a peon that may not add models", pool), server.Http);
        var refused = await Assert.ThrowsAsync<TaivernsException>(() => peonKey.AddLocalModelAsync("my-image-model", new Dictionary<string, FileInfo> { ["vae"] = small }, ForTestPlugin(), cancellation: Cancellation));
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);

        var added = await client.AddLocalModelAsync("my-image-model", new Dictionary<string, FileInfo> { ["diffusion"] = big, ["vae"] = small }, ForTestPlugin(), cancellation: Cancellation);
        var worker = await StartAsync(user.StartWorkerAsync(pool));
        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: added.Name), Cancellation);
        await job.ResultAsync(Cancellation);

        var expected = new[] { ("diffusion", Sha256Of(big)), ("vae", Sha256Of(small)) };
        Assert.Equal(expected, added.Files.Select(file => (file.Role, file.Sha256)));
        Assert.All(added.Files, file => Assert.Null(file.Url));
        Assert.Equal(expected, worker.Plugin.LoadedFiles);
        Assert.Equal(expected.Select(file => file.Item2).Order(StringComparer.Ordinal), worker.Worker.ModelCache.Files());
        Assert.Equal(expected.Select(file => file.Item2), Assert.Single(job.Job.Attempts).Record!.Model!.Files);

        var board = await server.CallAsync<JsonElement>(HttpMethod.Get, $"/pools/{pool}/board", user.AccountKey, null);
        var onDisk = board.GetProperty("workers")[0].GetProperty("modelsOnDisk").EnumerateArray().Select(model => (model.GetProperty("name").GetString(), model.GetProperty("version").GetInt32()));
        Assert.Equal([(added.Name, added.Version)], onDisk);
        var declared = board.GetProperty("workers")[0].GetProperty("plugins")[0].GetProperty("roles").Deserialize<List<Worker.FileRole>>(Wire.Json)!;
        Assert.Equivalent(worker.Plugin.Roles, declared, strict: true);
    }

    [Fact]
    public async Task A_versions_files_keep_their_names_and_the_worker_hands_them_over_in_one_folder_under_them()
    {
        var (user, pool, client) = await NewPoolAsync("named files");
        var network = FakeFile("a network", 2048);
        var weights = FakeFile("its weights", 4096);
        var refused = await Assert.ThrowsAsync<TaivernsException>(() => client.AddLocalModelAsync("my-matting-model", [new LocalModelFile("network", network, "../model.onnx")], ForTestPlugin(), cancellation: Cancellation));
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);

        var named = await client.AddLocalModelAsync("my-matting-model", [new LocalModelFile("network", network, "onnx/model.onnx"), new LocalModelFile("data", weights, "onnx/model.onnx_data")], ForTestPlugin(), cancellation: Cancellation);
        var byOwnName = await client.AddLocalModelAsync("my-image-model", new Dictionary<string, FileInfo> { ["weights"] = weights }, ForTestPlugin(), cancellation: Cancellation);
        // A version made before files had names: the worker hands its files over as the cache keeps them.
        var unnamed = await client.AddModelVersionAsync("my-old-model", ForTestPlugin() with { Files = [new ModelFile("weights", Sha256Of(weights), weights.Length)] }, Cancellation);
        var worker = await StartAsync(user.StartWorkerAsync(pool));
        foreach (var model in new[] { named, byOwnName, unnamed })
        {
            var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: model.Name), Cancellation);
            await job.ResultAsync(Cancellation);
        }

        Assert.Equal(["onnx/model.onnx", "onnx/model.onnx_data"], named.Files.Select(file => file.Path));
        Assert.Equal([weights.Name], byOwnName.Files.Select(file => file.Path));
        Assert.Equal([null], unnamed.Files.Select(file => file.Path));
        Assert.Equal(named.Files.Select(file => file.Path), (await client.GetModelAsync("my-matting-model", Cancellation)).Current.Files.Select(file => file.Path));
        Assert.Equal([("network", "onnx/model.onnx"), ("data", "onnx/model.onnx_data"), ("weights", weights.Name), ("weights", null)], worker.Plugin.LoadedNames);
        Assert.Equal([Sha256Of(network), Sha256Of(weights), Sha256Of(weights), Sha256Of(weights)], worker.Plugin.LoadedFiles.Select(file => file.Sha256));
    }

    [Fact]
    public async Task A_new_version_moves_the_name_and_an_old_one_still_runs()
    {
        var (user, pool, client) = await NewPoolAsync("versions");
        var first = await client.AddLocalModelAsync("my-image-model", new Dictionary<string, FileInfo> { ["weights"] = FakeFile("first weights", 2048) }, ForTestPlugin(), cancellation: Cancellation);
        var second = await client.AddLocalModelAsync("my-image-model", new Dictionary<string, FileInfo> { ["weights"] = FakeFile("second weights", 2048) }, ForTestPlugin(), cancellation: Cancellation);
        var worker = await StartAsync(user.StartWorkerAsync(pool));

        var latest = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: "my-image-model"), Cancellation);
        await latest.ResultAsync(Cancellation);
        var pinned = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: $"my-image-model@{first.Version}"), Cancellation);
        await pinned.ResultAsync(Cancellation);
        await client.SetCurrentModelVersionAsync("my-image-model", first.Version, Cancellation);
        var back = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: "my-image-model"), Cancellation);
        await back.ResultAsync(Cancellation);

        Assert.Equal([second.Version, first.Version, first.Version], new[] { latest, pinned, back }.Select(job => job.Job.ModelVersion));
        Assert.Equal(["my-image-model@2", "my-image-model@1"], worker.Plugin.Loaded);
        Assert.Equal(2, (await client.ListModelVersionsAsync("my-image-model", Cancellation)).Count);
    }

    [Fact]
    public async Task A_model_that_needs_a_newer_plugin_waits_for_a_worker_that_has_it()
    {
        var (user, pool, client) = await NewPoolAsync("plugin versions");
        var model = await client.AddLocalModelAsync("my-image-model", new Dictionary<string, FileInfo> { ["weights"] = FakeFile("weights for a new plugin", 1024) }, ForTestPlugin("2.0"), cancellation: Cancellation);
        await StartAsync(user.StartWorkerWithPluginAsync("1.9.9", pool));
        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: model.Name), Cancellation);
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        Assert.Equal((JobState.Queued, WaitingReason.NoPlugin), ((await job.RefreshAsync(Cancellation)).State, job.Job.Waiting?.Reason));

        var newer = await StartAsync(user.StartWorkerWithPluginAsync("2.0.1", pool));
        await job.ResultAsync(Cancellation);
        Assert.Equal([$"{model.Name}@{model.Version}"], newer.Plugin.Loaded);
        Assert.Equal(newer.Plugin.Version, Assert.Single(job.Job.Attempts).Record!.PluginVersion);
    }

    [Fact]
    public async Task A_model_on_a_hub_is_added_from_its_metadata_and_the_worker_downloads_it_from_the_hub()
    {
        var (user, pool, client) = await NewPoolAsync("a hub's model");
        var weights = File.ReadAllBytes(FakeFile("weights on the hub", 10_000).FullName);
        var config = "{ \"steps\": 4 }"u8.ToArray();
        var hub = FakeHub.Start("my-org/my-image-model", new string('c', 40), new Dictionary<string, (byte[] Bytes, bool Lfs)> { ["model.safetensors"] = (weights, true), ["config.json"] = (config, false) });
        disposables.Add(hub);

        var added = await client.AddHuggingFaceModelAsync("my-image-model", "my-org/my-image-model", new Dictionary<string, string> { ["diffusion"] = "model.safetensors", ["config"] = "config.json" }, ForTestPlugin(), hub: new HuggingFace(server.Http, hub.Url), cancellation: Cancellation);
        Assert.Equal(0, hub.Downloads("model.safetensors"));
        var worker = await StartAsync(user.StartWorkerAsync(pool));
        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: added.Name), Cancellation);
        await job.ResultAsync(Cancellation);

        Assert.Equal([("diffusion", Convert.ToHexStringLower(SHA256.HashData(weights))), ("config", Convert.ToHexStringLower(SHA256.HashData(config)))], worker.Plugin.LoadedFiles);
        Assert.Equal((FakeHub.Licence, $"huggingface:my-org/my-image-model@{hub.Commit}"), (added.Licence, added.Source));
        Assert.All(added.Files, file => Assert.StartsWith(hub.Url.ToString(), file.Url));
        Assert.Equal(1, hub.Downloads("model.safetensors"));
    }

    /// <summary>A model hub on localhost: the metadata of one repository at one commit, and its files.</summary>
    private sealed class FakeHub : IAsyncDisposable
    {
        public const string Licence = "my-licence";

        private readonly HttpListener listener = new();
        private readonly Dictionary<string, int> downloads = [];
        private Task serving = Task.CompletedTask;

        public Uri Url { get; private init; } = null!;
        public string Commit { get; private init; } = null!;

        public int Downloads(string path) { lock (downloads) return downloads.GetValueOrDefault(path); }

        public static FakeHub Start(string repo, string commit, IReadOnlyDictionary<string, (byte[] Bytes, bool Lfs)> files)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var hub = new FakeHub { Url = new Uri($"http://127.0.0.1:{port}/"), Commit = commit };
            hub.listener.Prefixes.Add(hub.Url.ToString());
            hub.listener.Start();
            var siblings = files.Select(file => file.Value.Lfs
                ? (object)new { rfilename = file.Key, size = 134, lfs = new { sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Value.Bytes)), size = file.Value.Bytes.Length, pointerSize = 134 } }
                : new { rfilename = file.Key, size = file.Value.Bytes.Length });
            var metadata = JsonSerializer.SerializeToUtf8Bytes(new { sha = commit, cardData = new { license = Licence }, siblings });
            hub.serving = Task.Run(async () =>
            {
                while (hub.listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await hub.listener.GetContextAsync(); } catch (Exception) { return; }
                    var path = context.Request.Url!.AbsolutePath;
                    var file = files.FirstOrDefault(candidate => path == $"/{repo}/resolve/{commit}/{candidate.Key}");
                    byte[]? body = path == $"/api/models/{repo}/revision/main" ? metadata : file.Value.Bytes;
                    if (file.Key is not null) lock (hub.downloads) hub.downloads[file.Key] = hub.downloads.GetValueOrDefault(file.Key) + 1;
                    context.Response.StatusCode = body is null ? 404 : 200;
                    if (body is not null) await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            });
            return hub;
        }

        public async ValueTask DisposeAsync()
        {
            if (listener.IsListening) listener.Stop();
            await serving;
            listener.Close();
        }
    }
}
