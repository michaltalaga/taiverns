using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Plugins.StableDiffusionCpp;
using Taiverns.Worker.Plugins.TrellisCpp;
using WireModelFile = Taiverns.Client.ModelFile;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs on an NVIDIA GPU under Windows, so only where the machine names an engine and a model:
/// <list type="bullet">
/// <item><c>TAIVERNS_TRELLIS_ENGINE</c>: a folder with a build of the trellis-cpp plugin's release of trellis.cpp;</item>
/// <item><c>TAIVERNS_TRELLIS_MODEL</c>: the model's files, as <c>role=path</c> separated by <c>;</c> (<c>ss_flow=…;ss_dec=…;…</c>);</item>
/// <item><c>TAIVERNS_TRELLIS_PICTURE</c>, if wanted: a picture of a subject cut out, with transparency; else one is drawn.</item>
/// </list>
/// </summary>
public sealed class MeshGpuFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_TRELLIS_ENGINE", Model = "TAIVERNS_TRELLIS_MODEL", Picture = "TAIVERNS_TRELLIS_PICTURE";

    public MeshGpuFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs on an NVIDIA GPU under Windows: set {Engine} to a folder with the trellis-cpp plugin's engine, and {Model} to a model's files, as role=path;role=path.";
    }

    public static List<(string Role, FileInfo File)> ModelFiles() => Environment.GetEnvironmentVariable(Model)!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .Select(pair => (pair[0], new FileInfo(pair[1])))
        .ToList();
}

/// <summary>
/// A mesh quest end to end, on the machine's GPU: a quest giver posts a picture, and the trellis-cpp plugin of a peon brings
/// back its mesh. The model's files are found by hash in their folders, as a peon started with <c>--models</c> finds them.
/// </summary>
[Collection(nameof(Server))]
public sealed class TrellisCppTests(Server server)
{
    [MeshGpuFact]
    public async Task A_mesh_quest_comes_back_with_the_mesh_of_its_picture()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var cancellation = timeout.Token;
        var outputs = Directory.CreateTempSubdirectory("taiverns-trellis-loot-");
        var cache = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "taiverns-trellis-contract"));
        await using var logFile = new StreamWriter(Path.Combine(outputs.FullName, "peon.log")) { AutoFlush = true };
        void Log(string line)
        {
            lock (logFile) logFile.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}");
        }

        var plugin = new TrellisCppPlugin();
        var files = MeshGpuFactAttribute.ModelFiles();
        var folders = files.Select(file => file.File.Directory!).DistinctBy(folder => folder.FullName).ToList();
        var local = new LocalModelFiles(folders, new FileInfo(Path.Combine(cache.FullName, "local-models.json")), Log);
        var versionFiles = new List<WireModelFile>();
        foreach (var (role, file) in files)
        {
            var sha256 = await local.Sha256Async(file, cancellation);
            versionFiles.Add(new WireModelFile(role, sha256, file.Length, $"https://models.invalid/{sha256}"));
        }
        var user = await server.NewUserAsync("a sculptor");
        var pool = await user.OpenPoolAsync("meshes");
        using var client = await user.NewClientAsync(pool);
        var model = await client.AddModelVersionAsync("my-mesh-model", new NewModelVersion(PluginNames.Of(plugin), [TrellisCppPlugin.Generate], versionFiles, plugin.Version), cancellation);

        plugin.LoadEngine(new DirectoryInfo(Environment.GetEnvironmentVariable(MeshGpuFactAttribute.Engine)!), Log);
        using var stop = new CancellationTokenSource();
        using var probe = new SystemMachineProbe(Log);
        var worker = new TaivernsWorker(new WorkerOptions(server.Url, await user.NewKeyAsync("worker", "a peon with a GPU"), [pool], cache) { ModelFolders = folders }, [plugin], probe, server.Http, log: Log);
        var running = Task.Run(() => worker.RunAsync(stop.Token), CancellationToken.None);
        try
        {
            var picture = Environment.GetEnvironmentVariable(MeshGpuFactAttribute.Picture) is { Length: > 0 } given ? new FileInfo(given) : Drawn(outputs);
            var seed = 42L;
            var job = await client.PostAsync(TrellisCppPlugin.Generate, new { seed, resolution = MeshRequest.DefaultResolution }, [picture], new JobOptions(Model: model.Name), cancellation);
            var progress = new List<Progress>();
            await foreach (var now in job.ProgressAsync(cancellation))
            {
                progress.Add(now);
                Log($"progress: {now.Stage} {now.Step}/{now.Steps}");
            }
            var result = await job.ResultAsync(cancellation);

            var loot = new FileInfo(Path.Combine(outputs.FullName, "mesh.glb"));
            await client.DownloadAsync(Assert.Single(result.Files), loot, cancellation);
            Log($"The loot: {loot.FullName}, {loot.Length} bytes; {result.Output}");
            var counts = Glb.Count(await File.ReadAllBytesAsync(loot.FullName, cancellation));
            Assert.True(counts.Triangles > 0, "the mesh has no triangles");
            Assert.Equal((counts.Triangles, counts.Vertices), (result.Output!["triangles"]!.GetValue<int>(), result.Output["vertices"]!.GetValue<int>()));
            Assert.NotEmpty(result.Output["stages"]!.AsArray());
            var record = Assert.Single(job.Job.Attempts).Record!;
            Assert.Equal(seed, record.Seed);
            Assert.Equal(MeshRequest.DefaultResolution, record.Parameters!["resolution"]!.GetValue<int>());
            Assert.Contains(progress, now => now is { Steps: > 0 });
        }
        finally
        {
            await stop.CancelAsync();
            try { await running; } catch (OperationCanceledException) { }
            plugin.Unload();
        }
    }

    /// <summary>A subject cut out, to make a mesh of: a shaded ball on a transparent background.</summary>
    private static FileInfo Drawn(DirectoryInfo folder)
    {
        const int size = 512;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var (dx, dy) = ((x - size / 2.0) / (size * 0.35), (y - size / 2.0) / (size * 0.35));
            var inside = dx * dx + dy * dy;
            if (inside > 1) continue;
            var light = Math.Clamp(0.35 + 0.65 * (Math.Sqrt(1 - inside) * 0.8 - dx * 0.3 - dy * 0.4), 0, 1);
            var at = (y * size + x) * 4;
            (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = ((byte)(220 * light), (byte)(80 * light), (byte)(60 * light), 255);
        }
        var file = new FileInfo(Path.Combine(folder.FullName, "picture.png"));
        File.WriteAllBytes(file.FullName, ImageFiles.Png(new Picture(size, size, 4, pixels), []));
        return file;
    }
}
