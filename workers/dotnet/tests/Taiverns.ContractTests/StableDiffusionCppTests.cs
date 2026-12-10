using System.Security.Cryptography;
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

/// <summary>A GPU test that also needs <c>TAIVERNS_SD_LORA</c>: a LoRA file made for the model of <c>TAIVERNS_SD_MODEL</c>.</summary>
public sealed class GpuLoraFactAttribute : FactAttribute
{
    public const string Lora = "TAIVERNS_SD_LORA";

    public GpuLoraFactAttribute()
    {
        if (new GpuFactAttribute().Skip is { } skip) Skip = skip;
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Lora))) Skip = $"Runs on a GPU with a LoRA: set {Lora} to a LoRA file made for the model of {GpuFactAttribute.Model}.";
    }

    public static FileInfo LoraFile() => new(Environment.GetEnvironmentVariable(Lora)!);
}

/// <summary>
/// Plan step 1c end to end, on the machine's GPU: a quest giver posts image quests, and the stable-diffusion-cpp plugin of a
/// peon brings back the images. The model's files are found by hash in their folders, as a peon started with
/// <c>--models</c> finds them: nothing is uploaded or downloaded, and the version's URLs, which go nowhere, are never fetched.
/// The peon's cache stays in the temp folder between runs, so that the files are hashed once.
/// </summary>
[Collection(nameof(Server))]
public sealed class StableDiffusionCppTests(Server server)
{
    [GpuFact]
    public async Task An_edit_quest_comes_back_with_the_edited_image()
    {
        await using var run = await GpuRun.StartAsync(server);
        var cancellation = run.Cancellation;
        var seed = 42L;
        var input = new FileInfo(Path.Combine(run.Outputs.FullName, "input.png"));
        await File.WriteAllBytesAsync(input.FullName, ImageFiles.Png(Landscape(512, 384), []), cancellation);
        var job = await run.Client.PostAsync(StableDiffusionCppPlugin.Edit, new { prompt = "turn it into a watercolour", seed }, [input], new JobOptions(Model: run.Model.Name), cancellation);
        var progress = new List<Progress>();
        await foreach (var now in job.ProgressAsync(cancellation))
        {
            progress.Add(now);
            run.Log($"progress: {now.Stage} {now.Step}/{now.Steps} {now.Message}");
        }
        var result = await job.ResultAsync(cancellation);

        var image = await run.LootAsync(result, "loot");
        Assert.Equal((result.Output!["width"]!.GetValue<int>(), result.Output["height"]!.GetValue<int>()), (image.Width, image.Height));
        Assert.True(Spread(image.Data) > 10, "the loot is all one colour");
        var record = Assert.Single(job.Job.Attempts).Record!;
        Assert.Equal(seed, record.Seed);
        Assert.Equal(run.Model.Files.Select(file => file.Sha256), record.Model!.Files);
        Assert.Contains(progress, now => now is { Step: > 0, Steps: > 0 });
        Assert.Empty(run.Worker.ModelCache.Files().Except(run.Model.Files.Select(file => file.Sha256)));
    }

    /// <summary>
    /// Four quests of one prompt and seed, on one loaded model: none, with a LoRA, none again, the LoRA again. The LoRA changes
    /// the picture, the quest after it is the first one's again (nothing of the LoRA stayed in the model), the LoRA makes the
    /// same picture again, and its file, kept by hash, isn't fetched the second time.
    /// </summary>
    [GpuLoraFact]
    public async Task A_lora_changes_its_quests_image_alone_and_comes_from_the_peons_cache_the_next_time()
    {
        await using var run = await GpuRun.StartAsync(server);
        var cancellation = run.Cancellation;
        var lora = GpuLoraFactAttribute.LoraFile();
        string sha256;
        await using (var bytes = lora.OpenRead()) sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(bytes, cancellation));
        // A copy left by an earlier run would spare the first fetch, which the test checks.
        File.Delete(Path.Combine(GpuRun.Cache.FullName, "files", sha256));
        var strength = 0.8;

        async Task<(ImageResult Image, RunRecord Record)> QuestAsync(string name, bool withLora)
        {
            var input = new JsonObject { ["prompt"] = "a lighthouse on a cliff at sunset", ["seed"] = 42, ["width"] = 512, ["height"] = 512 };
            if (withLora) input["loras"] = new JsonArray(new JsonObject { ["file"] = sha256, ["strength"] = strength });
            var job = await run.Client.PostAsync(StableDiffusionCppPlugin.Generate, input, withLora ? [lora] : [], new JobOptions(Model: run.Model.Name), cancellation);
            var result = await job.ResultAsync(cancellation);
            return (await run.LootAsync(result, name), Assert.Single(job.Job.Attempts).Record!);
        }

        var before = await QuestAsync("without", withLora: false);
        var with = await QuestAsync("with", withLora: true);
        var after = await QuestAsync("without-after", withLora: false);
        var again = await QuestAsync("with-again", withLora: true);

        Assert.NotEqual(before.Image.Data, with.Image.Data);
        Assert.Equal(before.Image.Data, after.Image.Data);
        Assert.Equal(with.Image.Data, again.Image.Data);
        var recorded = Assert.Single(with.Record.Parameters!["loras"]!.AsArray())!;
        Assert.Equal((sha256, strength), (recorded["file"]!.GetValue<string>(), recorded["strength"]!.GetValue<double>()));
        Assert.Empty(after.Record.Parameters!["loras"]!.AsArray());
        Assert.NotNull(with.Record.Transfer?.Inputs);
        Assert.Null(again.Record.Transfer?.Inputs);
    }

    /// <summary>A peon with the plugin, on this machine's GPU, serving a fresh tAIvern with the model of <c>TAIVERNS_SD_MODEL</c>, and a quest giver of it.</summary>
    private sealed class GpuRun : IAsyncDisposable
    {
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromMinutes(30));
        private readonly CancellationTokenSource stop = new();
        private readonly StableDiffusionCppPlugin plugin = new();
        private readonly StreamWriter logFile;
        private Task running = Task.CompletedTask;

        private GpuRun(DirectoryInfo outputs)
        {
            Outputs = outputs;
            logFile = new StreamWriter(Path.Combine(outputs.FullName, "peon.log")) { AutoFlush = true };
        }

        /// <summary>The peon's cache, kept between runs so that the model's files are hashed once.</summary>
        public static DirectoryInfo Cache { get; } = new(Path.Combine(Path.GetTempPath(), "taiverns-sd-contract"));

        public DirectoryInfo Outputs { get; }
        public CancellationToken Cancellation => timeout.Token;
        public TaivernsClient Client { get; private set; } = null!;
        public ModelVersion Model { get; private set; } = null!;
        public TaivernsWorker Worker { get; private set; } = null!;

        public void Log(string line)
        {
            lock (logFile) logFile.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}");
        }

        public static async Task<GpuRun> StartAsync(Server server)
        {
            var run = new GpuRun(Directory.CreateTempSubdirectory("taiverns-sd-loot-"));
            var cancellation = run.Cancellation;

            // The model, by the hashes of files the machine has, through the index the peon reads.
            var files = GpuFactAttribute.ModelFiles();
            var folders = files.Select(file => file.File.Directory!).DistinctBy(folder => folder.FullName).ToList();
            var local = new LocalModelFiles(folders, new FileInfo(Path.Combine(Cache.FullName, "local-models.json")), run.Log);
            var versionFiles = new List<WireModelFile>();
            foreach (var (role, file) in files)
            {
                var sha256 = await local.Sha256Async(file, cancellation);
                versionFiles.Add(new WireModelFile(role, sha256, file.Length, $"https://models.invalid/{sha256}"));
            }
            var user = await server.NewUserAsync("an artist");
            var pool = await user.OpenPoolAsync("pictures");
            run.Client = await user.NewClientAsync(pool);
            run.Model = await run.Client.AddModelVersionAsync("my-image-model", new NewModelVersion(PluginNames.Of(run.plugin), [StableDiffusionCppPlugin.Edit, StableDiffusionCppPlugin.Generate], versionFiles, run.plugin.Version, Defaults: GpuFactAttribute.ModelDefaults()), cancellation);

            // The peon, with the plugin's engine loaded into this process, as the command loads it.
            var engine = run.plugin.LoadEngine(GpuFactAttribute.EngineFolder(), run.Log);
            run.Log($"Loaded {run.plugin.Release.Engine} {engine.Commit}, on {string.Join(", ", engine.Devices.Select(device => device.Name))}.");
            var probe = new SystemMachineProbe(run.Log);
            var options = new WorkerOptions(server.Url, await user.NewKeyAsync("worker", "a peon with a GPU"), [pool], Cache) { ModelFolders = folders };
            run.Worker = new TaivernsWorker(options, [run.plugin], probe, server.Http, log: run.Log);
            run.running = Task.Run(async () =>
            {
                using (probe) await run.Worker.RunAsync(run.stop.Token);
            }, CancellationToken.None);
            return run;
        }

        /// <summary>The loot's one image, kept in <see cref="Outputs"/> as <paramref name="name"/>.png.</summary>
        public async Task<ImageResult> LootAsync(Client.JobResult result, string name)
        {
            var loot = new FileInfo(Path.Combine(Outputs.FullName, $"{name}.png"));
            await Client.DownloadAsync(Assert.Single(result.Files), loot, Cancellation);
            var image = ImageResult.FromMemory(await File.ReadAllBytesAsync(loot.FullName, Cancellation), ColorComponents.RedGreenBlue);
            Log($"The loot: {loot.FullName}, {image.Width}x{image.Height}.");
            return image;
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
