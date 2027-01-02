using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.AcestepCpp;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs a real engine and model, so only where the machine names them:
/// <list type="bullet">
/// <item><c>TAIVERNS_ACESTEP_ENGINE</c>: a folder with a build of acestep.cpp;</item>
/// <item><c>TAIVERNS_ACESTEP_MODEL</c>: the model's files, as <c>role=path</c> separated by <c>;</c> (<c>lm=…;dit=…;…</c>).</item>
/// </list>
/// Without a GPU the engine runs on the CPU, which makes ten seconds with the smallest models in a minute or two.
/// </summary>
public sealed class SongEngineFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_ACESTEP_ENGINE", Model = "TAIVERNS_ACESTEP_MODEL";

    public SongEngineFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs a real engine: set {Engine} to a folder with the acestep-cpp plugin's engine, and {Model} to a model's files, as role=path;role=path.";
    }

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);

    public static List<(string Role, FileInfo File)> ModelFiles() => Environment.GetEnvironmentVariable(Model)!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .Select(pair => (pair[0], new FileInfo(pair[1])))
        .ToList();
}

/// <summary>
/// <c>music.generate</c> and <c>music.cover</c> end to end: a quest giver posts a description with lyrics, or with a song, and
/// the acestep-cpp plugin of a peon brings back the song, or its cover, through acestep.cpp's own server.
/// </summary>
[Collection(nameof(Server))]
public sealed class AcestepCppTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the model's files are hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-acestep-contract"));

    /// <summary>What a machine without a GPU is told of as, so that its peon takes the plugin and the engine runs on the CPU.</summary>
    private static readonly Machine WithGpu = new([new Gpu("the CPU, in a GPU's place", ["vulkan"], 16, null)], 32, 16);

    [SongEngineFact]
    public async Task A_song_quest_comes_back_with_a_song_about_as_long_as_asked_and_the_same_one_for_the_same_seed()
    {
        await using var run = await PluginRun.StartAsync(server, new AcestepCppPlugin(), SongEngineFactAttribute.EngineFolder(), "my-song-model", [AcestepCppPlugin.Music], SongEngineFactAttribute.ModelFiles(), null, Cache, standIn: WithGpu);
        var cancellation = run.Cancellation;
        var (prompt, lyrics, seconds, seed) = ("solemn choir, church organ", "[Chorus]\nIn tenebris lucem", 10, 7L);

        async Task<(byte[] Song, List<Progress> Progress)> MakeAsync()
        {
            var job = await run.Client.PostAsync(AcestepCppPlugin.Music, new { prompt, lyrics, language = "la", bpm = 90, seconds, seed }, [], new JobOptions(Model: run.Model.Name), cancellation);
            var progress = new List<Progress>();
            await foreach (var now in job.ProgressAsync(cancellation))
            {
                progress.Add(now);
                run.Log($"progress: {now}");
            }
            var result = await job.ResultAsync(cancellation);
            var loot = new FileInfo(Path.Combine(run.Outputs.FullName, $"song-{Guid.NewGuid():N}.wav"));
            await run.Client.DownloadAsync(Assert.Single(result.Files), loot, cancellation);
            run.Log($"The loot: {loot.FullName}, {loot.Length} bytes; {result.Output}");
            Assert.Equal((seed, lyrics), (result.Seed, result.Parameters!["lyrics"]!.GetValue<string>()));
            return (await File.ReadAllBytesAsync(loot.FullName, cancellation), progress);
        }

        var (song, progress) = await MakeAsync();
        var (again, _) = await MakeAsync();

        // The model ends a song at a beat of its own, so a little before or after the time asked for.
        Assert.InRange(Wav.Read(song).Seconds, seconds * 0.8, seconds * 1.2);
        Assert.Contains(progress, now => now is { Steps: > 0 });
        Assert.Equal(song, again);
    }

    [SongEngineFact]
    public async Task A_song_quest_with_a_song_comes_back_with_a_version_of_it_as_long_as_it_is()
    {
        await using var run = await PluginRun.StartAsync(server, new AcestepCppPlugin(), SongEngineFactAttribute.EngineFolder(), "my-song-model", [AcestepCppPlugin.Cover], SongEngineFactAttribute.ModelFiles(), null, Cache, standIn: WithGpu);
        var cancellation = run.Cancellation;
        var seconds = 10;
        var song = new FileInfo(Path.Combine(run.Outputs.FullName, "a-tune.mp3"));
        SoundFormats.All.Single(format => format.Name == "mp3").Write(Tune(seconds), song);

        var job = await run.Client.PostAsync(AcestepCppPlugin.Cover, new { prompt = "solemn choir, church organ", lyrics = "[Chorus]\nIn tenebris lucem", language = "la", seed = 7L }, [song], new JobOptions(Model: run.Model.Name), cancellation);
        var stages = new List<string?>();
        await foreach (var now in job.ProgressAsync(cancellation))
        {
            stages.Add(now.Stage);
            run.Log($"progress: {now}");
        }
        var result = await job.ResultAsync(cancellation);

        var loot = new FileInfo(Path.Combine(run.Outputs.FullName, "a-cover.wav"));
        await run.Client.DownloadAsync(Assert.Single(result.Files), loot, cancellation);
        run.Log($"The loot: {loot.FullName}, {loot.Length} bytes; {result.Output}");
        Assert.InRange(Wav.Read(await File.ReadAllBytesAsync(loot.FullName, cancellation)).Seconds, seconds * 0.9, seconds * 1.1);
        Assert.DoesNotContain("planning", stages);
    }

    /// <summary>A WAV of a tune, in one channel: half a second of each note of a scale, up and down.</summary>
    private static byte[] Tune(int seconds)
    {
        const int rate = 44_100;
        double[] scale = [261.6, 293.7, 329.6, 349.2, 392.0, 440.0, 392.0, 349.2, 329.6, 293.7];
        return Wav.Write([.. Enumerable.Range(0, seconds * rate).Select(at => (int)(8000 * Math.Sin(Math.Tau * scale[at * 2 / rate % scale.Length] * at / rate)))], channels: 1, rate);
    }
}
