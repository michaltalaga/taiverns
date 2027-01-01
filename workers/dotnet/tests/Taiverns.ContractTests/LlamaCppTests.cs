using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.LlamaCpp;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs a real engine and model, so only where the machine names them:
/// <list type="bullet">
/// <item><c>TAIVERNS_LLAMA_ENGINE</c>: a folder with the llama-cpp plugin's engine;</item>
/// <item><c>TAIVERNS_VOXCPM_MODEL</c>: VoxCPM2's files, as <c>role=path</c> separated by <c>;</c> (<c>model=…;mmproj=…</c>).</item>
/// </list>
/// Without a GPU the engine runs on the CPU, which takes some 5 seconds for each second of speech.
/// </summary>
public sealed class SpeechEngineFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_LLAMA_ENGINE", Model = "TAIVERNS_VOXCPM_MODEL";

    public SpeechEngineFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs a real engine: set {Engine} to a folder with the llama-cpp plugin's engine, and {Model} to VoxCPM2's files, as role=path;role=path.";
    }

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);

    public static List<(string Role, FileInfo File)> ModelFiles() => Environment.GetEnvironmentVariable(Model)!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .Select(pair => (pair[0], new FileInfo(pair[1])))
        .ToList();
}

/// <summary>
/// <c>speech.generate</c> end to end: a quest giver posts a script, and the llama-cpp plugin of a peon brings back the
/// recording and the voice made for it, through llama.cpp's own server; then another script, in that voice.
/// </summary>
[Collection(nameof(Server))]
public sealed class LlamaCppTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the model's files are hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-llama-contract"));

    /// <summary>What a machine without a GPU is told of as, so that its peon takes the plugin and the engine runs on the CPU.</summary>
    private static readonly Machine WithGpu = new([new Gpu("the CPU, in a GPU's place", ["vulkan"], 16, null)], 32, 16);

    [SpeechEngineFact]
    public async Task A_script_comes_back_as_a_recording_in_a_voice_that_another_script_can_be_read_in_and_the_same_one_for_the_same_seed()
    {
        await using var run = await PluginRun.StartAsync(server, new LlamaCppPlugin(), SpeechEngineFactAttribute.EngineFolder(), "my-speech-model", [LlamaCppPlugin.Speech], SpeechEngineFactAttribute.ModelFiles(), null, Cache, standIn: WithGpu);
        var cancellation = run.Cancellation;
        var (pause, seed) = (3, 7L);

        async Task<(IReadOnlyList<FileInfo> Files, double Seconds)> SayAsync(object input, params FileInfo[] files)
        {
            var job = await run.Client.PostAsync(LlamaCppPlugin.Speech, input, files, new JobOptions(Model: run.Model.Name), cancellation);
            await foreach (var now in job.ProgressAsync(cancellation)) run.Log($"progress: {now}");
            var result = await job.ResultAsync(cancellation);
            Assert.Equal(seed, result.Seed);
            var loot = new List<FileInfo>();
            foreach (var hash in result.Files)
            {
                loot.Add(new FileInfo(Path.Combine(run.Outputs.FullName, $"speech-{Guid.NewGuid():N}.wav")));
                await run.Client.DownloadAsync(hash, loot[^1], cancellation);
            }
            run.Log($"The loot: {string.Join(", ", loot.Select(file => file.FullName))}; {result.Output}");
            return (loot, Wav.Read(await File.ReadAllBytesAsync(loot[0].FullName, cancellation)).Seconds);
        }

        var (first, seconds) = await SayAsync(new { script = $"(shouting, furious) Hold the gate!\n[pause {pause}s]\n(whispering, afraid) They're coming.", voice = "an old commander, deep and rough voice", seed });
        Assert.Equal(2, first.Count);
        Assert.InRange(seconds, pause + 1, pause + 10);

        var (second, _) = await SayAsync(new { script = "Wait here.", seed }, first[1]);
        var (again, _) = await SayAsync(new { script = "Wait here.", seed }, first[1]);
        Assert.Equal(await File.ReadAllBytesAsync(Assert.Single(second).FullName, cancellation), await File.ReadAllBytesAsync(Assert.Single(again).FullName, cancellation));
    }
}
