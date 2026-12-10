using Taiverns.Client;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.TrellisCpp;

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

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);

    public static List<(string Role, FileInfo File)> ModelFiles() => Environment.GetEnvironmentVariable(Model)!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .Select(pair => (pair[0], new FileInfo(pair[1])))
        .ToList();

    public static FileInfo? PictureFile() => Environment.GetEnvironmentVariable(Picture) is { Length: > 0 } path ? new FileInfo(path) : null;
}

/// <summary>
/// <c>mesh.generate</c> end to end, on the machine's GPU: a quest giver posts a picture of a subject cut out, and the
/// trellis-cpp plugin of a peon brings back its mesh, through trellis.cpp's own server.
/// </summary>
[Collection(nameof(Server))]
public sealed class TrellisCppTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the model's files are hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-trellis-contract"));

    [MeshGpuFact]
    public async Task A_mesh_quest_comes_back_with_the_mesh_of_its_picture()
    {
        await using var run = await PluginRun.StartAsync(server, new TrellisCppPlugin(), MeshGpuFactAttribute.EngineFolder(), "my-mesh-model", [TrellisCppPlugin.Generate], MeshGpuFactAttribute.ModelFiles(), null, Cache);
        var cancellation = run.Cancellation;
        var picture = MeshGpuFactAttribute.PictureFile() ?? await DrawnAsync(run.Outputs, cancellation);
        var seed = 42L;

        var job = await run.Client.PostAsync(TrellisCppPlugin.Generate, new { seed, resolution = MeshRequest.DefaultResolution }, [picture], new JobOptions(Model: run.Model.Name), cancellation);
        var progress = new List<Progress>();
        await foreach (var now in job.ProgressAsync(cancellation))
        {
            progress.Add(now);
            run.Log($"progress: {now.Stage} {now.Step}/{now.Steps} {now.Message}");
        }
        var result = await job.ResultAsync(cancellation);

        var loot = new FileInfo(Path.Combine(run.Outputs.FullName, "mesh.glb"));
        await run.Client.DownloadAsync(Assert.Single(result.Files), loot, cancellation);
        run.Log($"The loot: {loot.FullName}, {loot.Length} bytes; {result.Output}");
        var counts = Glb.Count(await File.ReadAllBytesAsync(loot.FullName, cancellation));
        Assert.True(counts.Triangles > 0, "the mesh has no triangles");
        Assert.Equal((counts.Triangles, counts.Vertices), (result.Output!["triangles"]!.GetValue<int>(), result.Output["vertices"]!.GetValue<int>()));
        Assert.NotEmpty(result.Output["stages"]!.AsArray());
        var record = Assert.Single(job.Job.Attempts).Record!;
        Assert.Equal(run.Model.Files.Select(file => file.Sha256), record.Model!.Files);
        Assert.Equal(seed, record.Seed);
        Assert.Equal(MeshRequest.DefaultResolution, record.Parameters!["resolution"]!.GetValue<int>());
        Assert.Contains(progress, now => now is { Steps: > 0 });
    }

    /// <summary>A subject cut out, to make a mesh of: a shaded ball on a transparent background.</summary>
    private static async Task<FileInfo> DrawnAsync(DirectoryInfo folder, CancellationToken cancellation)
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
        await File.WriteAllBytesAsync(file.FullName, ImageFiles.Png(new Picture(size, size, 4, pixels), []), cancellation);
        return file;
    }
}
