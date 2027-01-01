using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Mcp;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Sa3Cpp;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs a real engine and model, so only where the machine names them:
/// <list type="bullet">
/// <item><c>TAIVERNS_SA3_ENGINE</c>: a folder with a build of the sa3-cpp plugin's release of sa3.cpp;</item>
/// <item><c>TAIVERNS_SA3_MODEL</c>: the model's files, as <c>role=path</c> separated by <c>;</c> (<c>diffusion=…;vae=…;…</c>).</item>
/// </list>
/// Without a GPU the engine runs on the CPU, which makes a few seconds of sound with a small model in a minute.
/// </summary>
public sealed class SoundEngineFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_SA3_ENGINE", Model = "TAIVERNS_SA3_MODEL";

    public SoundEngineFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs a real engine: set {Engine} to a folder with the sa3-cpp plugin's engine, and {Model} to a model's files, as role=path;role=path.";
    }

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);

    public static List<(string Role, FileInfo File)> ModelFiles() => Environment.GetEnvironmentVariable(Model)!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .Select(pair => (pair[0], new FileInfo(pair[1])))
        .ToList();
}

/// <summary>
/// <c>sound.generate</c> end to end: a quest giver posts descriptions, and the sa3-cpp plugin of a peon brings back a sound
/// for each, through sa3.cpp's own server.
/// </summary>
[Collection(nameof(Server))]
public sealed class Sa3CppTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the model's files are hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-sa3-contract"));

    /// <summary>What a machine without a GPU is told of as, so that its peon takes the plugin and the engine runs on the CPU.</summary>
    private static readonly Machine WithGpu = new([new Gpu("the CPU, in a GPU's place", ["vulkan"], 16, null)], 32, 16);

    [SoundEngineFact]
    public async Task A_sound_quest_comes_back_with_a_sound_as_long_as_asked_and_the_same_one_for_the_same_seed()
    {
        await using var run = await PluginRun.StartAsync(server, new Sa3CppPlugin(), SoundEngineFactAttribute.EngineFolder(), "my-sound-model", [Sa3CppPlugin.Sound], SoundEngineFactAttribute.ModelFiles(), null, Cache, standIn: WithGpu);
        var cancellation = run.Cancellation;
        var (prompt, seconds) = ("footsteps on gravel, close, crisp", 2.5);

        async Task<(byte[] Sound, JobOutcome Outcome)> MakeAsync(long seed, string format = "wav")
        {
            var job = await run.Client.PostAsync(Sa3CppPlugin.Sound, new { prompt, seconds, seed, format }, [], new JobOptions(Model: run.Model.Name), cancellation);
            var progress = new List<Progress>();
            await foreach (var now in job.ProgressAsync(cancellation))
            {
                progress.Add(now);
                run.Log($"progress: {now}");
            }
            var result = await job.ResultAsync(cancellation);
            var loot = new FileInfo(Path.Combine(run.Outputs.FullName, $"sound-{seed}-{Guid.NewGuid():N}.{format}"));
            await run.Client.DownloadAsync(Assert.Single(result.Files), loot, cancellation);
            run.Log($"The loot: {loot.FullName}, {loot.Length} bytes; {result.Output}");
            return (await File.ReadAllBytesAsync(loot.FullName, cancellation), new JobOutcome(result.Seed, result.Output!["seconds"]!.GetValue<double>(), result.Parameters!["prompt"]!.GetValue<string>(), progress));
        }

        var (first, outcome) = await MakeAsync(7);
        var (again, _) = await MakeAsync(7);
        var (other, _) = await MakeAsync(8);
        var (smaller, _) = await MakeAsync(7, "opus");

        Assert.Equal(seconds, Wav.Read(first).Seconds, 0.01);
        Assert.Equal((7, prompt), (outcome.Seed, outcome.Prompt));
        Assert.Equal(seconds, outcome.Seconds, 0.01);
        Assert.Contains(outcome.Progress, now => now is { Steps: > 0 });
        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.Equal(".opus", JobTools.ExtensionOf(smaller));
        Assert.True(smaller.Length < first.Length);
    }

    private sealed record JobOutcome(long? Seed, double Seconds, string Prompt, IReadOnlyList<Progress> Progress);
}
