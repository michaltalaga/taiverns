using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Plugins.StableDiffusionCpp;
using WireModelFile = Taiverns.Client.ModelFile;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs on a GPU, so only where the machine names an engine and a model:
/// <list type="bullet">
/// <item><c>TAIVERNS_SD_ENGINE</c>: a folder with a build of the plugin's release of stable-diffusion.cpp;</item>
/// <item><c>TAIVERNS_SD_MODEL</c>: the model's files, as <c>role=path</c> separated by <c>;</c> (<c>diffusion=…;vae=…;text-encoder=…</c>);</item>
/// <item><c>TAIVERNS_SD_DEFAULTS</c>, if wanted: the model version's defaults, as JSON (<c>{"steps":20,"cfg":4}</c>).</item>
/// </list>
/// </summary>
public sealed class GpuFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_SD_ENGINE", Model = "TAIVERNS_SD_MODEL", Defaults = "TAIVERNS_SD_DEFAULTS";

    public GpuFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs on a GPU: set {Engine} to a folder with the stable-diffusion-cpp plugin's engine, and {Model} to a model's files, as role=path;role=path.";
    }

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);

    public static List<(string Role, FileInfo File)> ModelFiles() => Environment.GetEnvironmentVariable(Model)!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .Select(pair => (pair[0], new FileInfo(pair[1])))
        .ToList();

    public static JsonNode? ModelDefaults() => Environment.GetEnvironmentVariable(Defaults) is { Length: > 0 } json ? JsonNode.Parse(json) : null;
}

/// <summary>
/// Plan step 1c end to end, on the machine's GPU: a quest giver posts an <c>image.edit</c> quest, and the stable-diffusion-cpp
/// plugin of a peon brings back the edited image. The model's files are found by hash in their folders, as a peon started with
/// <c>--models</c> finds them: nothing is uploaded or downloaded, and the version's URLs, which go nowhere, are never fetched.
/// The peon's cache stays in the temp folder between runs, so that the files are hashed once.
/// </summary>
[Collection(nameof(Server))]
public sealed class StableDiffusionCppTests(Server server)
{
    [GpuFact]
    public async Task An_edit_quest_comes_back_with_the_edited_image()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var cancellation = timeout.Token;
        var cache = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "taiverns-sd-contract"));
        var outputs = Directory.CreateTempSubdirectory("taiverns-sd-loot-");
        await using var logFile = new StreamWriter(Path.Combine(outputs.FullName, "peon.log")) { AutoFlush = true };
        void Log(string line)
        {
            lock (logFile) logFile.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}");
        }

        // The model, by the hashes of files the machine has, through the index the peon reads.
        var files = GpuFactAttribute.ModelFiles();
        var folders = files.Select(file => file.File.Directory!).DistinctBy(folder => folder.FullName).ToList();
        var local = new LocalModelFiles(folders, new FileInfo(Path.Combine(cache.FullName, "local-models.json")), Log);
        var versionFiles = new List<WireModelFile>();
        foreach (var (role, file) in files)
        {
            var sha256 = await local.Sha256Async(file, cancellation);
            versionFiles.Add(new WireModelFile(role, sha256, file.Length, $"https://models.invalid/{sha256}"));
        }
        var plugin = new StableDiffusionCppPlugin();
        var user = await server.NewUserAsync("an artist");
        var pool = await user.OpenPoolAsync("pictures");
        using var client = await user.NewClientAsync(pool);
        var model = await client.AddModelVersionAsync("my-image-model", new NewModelVersion(PluginNames.Of(plugin), [StableDiffusionCppPlugin.Edit, StableDiffusionCppPlugin.Generate], versionFiles, plugin.Version, Defaults: GpuFactAttribute.ModelDefaults()), cancellation);

        // The peon, with the plugin's engine loaded into this process, as the command loads it.
        var engine = plugin.LoadEngine(GpuFactAttribute.EngineFolder(), Log);
        Log($"Loaded {plugin.Release.Engine} {engine.Commit}, on {string.Join(", ", engine.Devices.Select(device => device.Name))}.");
        using var probe = new SystemMachineProbe(Log);
        var options = new WorkerOptions(server.Url, await user.NewKeyAsync("worker", "a peon with a GPU"), [pool], cache) { ModelFolders = folders };
        var worker = new TaivernsWorker(options, [plugin], probe, server.Http, log: Log);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => worker.RunAsync(stop.Token), CancellationToken.None);
        try
        {
            var seed = 42L;
            var input = new FileInfo(Path.Combine(outputs.FullName, "input.png"));
            await File.WriteAllBytesAsync(input.FullName, ImageFiles.Png(Landscape(512, 384), []), cancellation);
            var job = await client.PostAsync(StableDiffusionCppPlugin.Edit, new { prompt = "turn it into a watercolour", seed }, [input], new JobOptions(Model: model.Name), cancellation);
            var progress = new List<Progress>();
            await foreach (var now in job.ProgressAsync(cancellation))
            {
                progress.Add(now);
                Log($"progress: {now.Stage} {now.Step}/{now.Steps} {now.Message}");
            }
            var result = await job.ResultAsync(cancellation);

            var loot = new FileInfo(Path.Combine(outputs.FullName, "loot.png"));
            await client.DownloadAsync(Assert.Single(result.Files), loot, cancellation);
            var image = ImageResult.FromMemory(await File.ReadAllBytesAsync(loot.FullName, cancellation), ColorComponents.RedGreenBlue);
            Log($"The loot: {loot.FullName}, {image.Width}x{image.Height}.");
            Assert.Equal((result.Output!["width"]!.GetValue<int>(), result.Output["height"]!.GetValue<int>()), (image.Width, image.Height));
            Assert.True(Spread(image.Data) > 10, "the loot is all one colour");
            var record = Assert.Single(job.Job.Attempts).Record!;
            Assert.Equal(seed, record.Seed);
            Assert.Equal(model.Files.Select(file => file.Sha256), record.Model!.Files);
            Assert.Contains(progress, now => now is { Step: > 0, Steps: > 0 });
            Assert.Empty(worker.ModelCache.Files().Except(model.Files.Select(file => file.Sha256)));
        }
        finally
        {
            await stop.CancelAsync();
            try { await running; } catch (OperationCanceledException) { }
            plugin.Unload();
        }
    }

    /// <summary>A small drawn landscape to edit: sky, a sun, hills, a house.</summary>
    private static Picture Landscape(int width, int height)
    {
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var hill = height * 0.62 + Math.Sin(x / (double)width * Math.PI * 2) * height * 0.06;
            var (sunX, sunY) = (width * 0.75, height * 0.25);
            (int, int, int) colour = (x - sunX) * (x - sunX) + (y - sunY) * (y - sunY) < height * height * 0.01 ? (250, 200, 60)
                : x > width * 0.2 && x < width * 0.38 && y > height * 0.48 && y < hill + 10 ? (150, 60, 40)
                : y > hill ? (60, 140 + y % 3 * 10, 60)
                : (110 + y * 100 / height, 170 + y * 60 / height, 240);
            var at = (y * width + x) * 3;
            (pixels[at], pixels[at + 1], pixels[at + 2]) = ((byte)colour.Item1, (byte)colour.Item2, (byte)colour.Item3);
        }
        return new Picture(width, height, 3, pixels);
    }

    /// <summary>The standard deviation of an image's bytes: near 0 for an image of one colour.</summary>
    private static double Spread(byte[] pixels)
    {
        var mean = pixels.Average(value => (double)value);
        return Math.Sqrt(pixels.Average(value => (value - mean) * (value - mean)));
    }
}
