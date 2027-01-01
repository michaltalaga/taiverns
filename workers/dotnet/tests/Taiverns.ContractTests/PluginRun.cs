using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Engines;
using WireModelFile = Taiverns.Client.ModelFile;

namespace Taiverns.ContractTests;

/// <summary>
/// A peon with one plugin and its engine, on this machine, serving a fresh tAIvern with a model the machine has, and a quest
/// giver of it: for the tests that run a real engine. The model's files are found by hash in their folders, as a peon
/// started with <c>--models</c> finds them: nothing is uploaded or downloaded, and the version's URLs, which go nowhere, are
/// never fetched. The peon's cache stays in the temp folder between runs, so that the files are hashed once.
/// </summary>
internal sealed class PluginRun : IAsyncDisposable
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromMinutes(30));
    private readonly CancellationTokenSource stop = new();
    private readonly IEnginePlugin plugin;
    private readonly StreamWriter logFile;
    private Task running = Task.CompletedTask;

    private PluginRun(IEnginePlugin plugin, DirectoryInfo outputs)
    {
        this.plugin = plugin;
        Outputs = outputs;
        logFile = new StreamWriter(Path.Combine(outputs.FullName, "peon.log")) { AutoFlush = true };
    }

    /// <summary>Where the run keeps its loot and the peon's log, in the temp folder.</summary>
    public DirectoryInfo Outputs { get; }
    public CancellationToken Cancellation => timeout.Token;
    public TaivernsClient Client { get; private set; } = null!;
    public ModelVersion Model { get; private set; } = null!;
    public TaivernsWorker Worker { get; private set; } = null!;

    public void Log(string line, Tone tone = Tone.Plain)
    {
        lock (logFile) logFile.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}");
    }

    /// <summary>
    /// The run of <paramref name="plugin"/>, its engine loaded from <paramref name="engine"/> into this process, as the command
    /// loads it, with the model <paramref name="model"/> of <paramref name="files"/> for <paramref name="kinds"/>, and the peon's
    /// cache in <paramref name="cache"/>; with no model, and none of its files and kinds, for a plugin that runs none. With <paramref name="named"/>, the version names each file by its own name, so that files
    /// that find each other by name, beside each other in one folder, do. With <paramref name="standIn"/>, a machine without a GPU
    /// is told of as that one instead, for an engine that also runs on the CPU, though its plugin asks for a GPU.
    /// </summary>
    public static async Task<PluginRun> StartAsync(Server server, IEnginePlugin plugin, DirectoryInfo engine, string? model, IReadOnlyList<string> kinds, IReadOnlyList<(string Role, FileInfo File)> files, JsonNode? defaults, DirectoryInfo cache, bool named = false, Machine? standIn = null)
    {
        var run = new PluginRun(plugin, Directory.CreateTempSubdirectory($"taiverns-{PluginNames.Of(plugin)}-loot-"));
        var cancellation = run.Cancellation;

        // The model, by the hashes of files the machine has, through the index the peon reads.
        var folders = files.Select(file => file.File.Directory!).DistinctBy(folder => folder.FullName).ToList();
        var local = new LocalModelFiles(folders, new FileInfo(Path.Combine(cache.FullName, "local-models.json")), run.Log);
        var versionFiles = new List<WireModelFile>();
        foreach (var (role, file) in files)
        {
            var sha256 = await local.Sha256Async(file, cancellation);
            versionFiles.Add(new WireModelFile(role, sha256, file.Length, $"https://models.invalid/{sha256}") { Path = named ? file.Name : null });
        }
        var user = await server.NewUserAsync("an artist");
        var pool = await user.OpenPoolAsync("pictures");
        run.Client = await user.NewClientAsync(pool);
        if (model is not null) run.Model = await run.Client.AddModelVersionAsync(model, new NewModelVersion(PluginNames.Of(plugin), kinds, versionFiles, plugin.Version, Defaults: defaults), cancellation);

        // The engine is one of the person's own to the test, as it would be to the peon: it runs where the peon runs such a build.
        var probe = new SystemMachineProbe(run.Log);
        var machine = probe.Describe();
        var loaded = plugin.LoadEngine(engine, EngineChooser.GpuFor(null, machine.Gpus), run.Log);
        run.Log($"Loaded {plugin.Release.Engine} {loaded.Version ?? loaded.Commit}, on {string.Join(", ", loaded.Devices.Select(device => device.Name))}.");
        var options = new WorkerOptions(server.Url, await user.NewKeyAsync("worker", "a peon with a GPU", pool), cache) { ModelFolders = folders };
        run.Worker = new TaivernsWorker(options, [plugin], standIn is not null && machine.Gpus.Count == 0 ? new FixedMachineProbe(standIn) : probe, server.Http, log: run.Log);
        run.running = Task.Run(async () =>
        {
            using (probe) await run.Worker.RunAsync(run.stop.Token);
        }, CancellationToken.None);
        return run;
    }

    /// <summary>A file of the loot, by its sha256, kept in <see cref="Outputs"/> as <paramref name="name"/>.png.</summary>
    public async Task<FileInfo> LootAsync(string sha256, string name)
    {
        var loot = new FileInfo(Path.Combine(Outputs.FullName, $"{name}.png"));
        await Client.DownloadAsync(sha256, loot, Cancellation);
        Log($"The loot: {loot.FullName}.");
        return loot;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await running; } catch (OperationCanceledException) { }
        plugin.Unload();
        Client?.Dispose();
        await logFile.DisposeAsync();
        stop.Dispose();
        timeout.Dispose();
    }
}
