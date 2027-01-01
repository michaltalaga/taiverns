using System.IO.Compression;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Mcp;
using Taiverns.Worker.Plugins.Bloodshot;

namespace Taiverns.ContractTests;

/// <summary>
/// Builds and runs real films, so only where the machine names the engine's folder in <c>TAIVERNS_BLOODSHOT_ENGINE</c>: the bloodshot
/// plugin's pack for this system, unpacked; on Windows, Microsoft's libraries are fetched into it first. Without a GPU Bloodshot draws on the
/// CPU, which makes a few small frames in seconds; the first build takes a minute.
/// </summary>
public sealed class FilmEngineFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_BLOODSHOT_ENGINE";

    public FilmEngineFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine))) Skip = $"Builds and runs real films: set {Engine} to a folder with the bloodshot plugin's engine.";
    }

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);
}

/// <summary>
/// <c>video.render</c> end to end: a quest giver posts a film's code, and the bloodshot plugin of a peon of the same user brings
/// back the video; and what a film's program reaches of the peon's machine: nothing but its own folder.
/// </summary>
[Collection(nameof(Server))]
public sealed class BloodshotTests(Server server)
{
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-bloodshot-contract"));

    /// <summary>What a machine without a GPU is told of as, so that its peon takes the plugin.</summary>
    private static readonly Machine WithGpu = new([new Gpu("the CPU, in a GPU's place", ["vulkan"], 16, null)], 32, 16);

    [FilmEngineFact]
    public async Task A_film_quest_comes_back_with_the_video_of_its_own_code_and_code_that_doesnt_build_with_the_compilers_words()
    {
        var engine = FilmEngineFactAttribute.EngineFolder();
        if (OperatingSystem.IsWindows() && !MicrosoftLibraries.In(engine)) await new MicrosoftLibraries().FinishAsync(engine, CancellationToken.None);
        await using var run = await PluginRun.StartAsync(server, new BloodshotPlugin(), engine, null, [], [], null, Cache, standIn: WithGpu);
        var cancellation = run.Cancellation;
        // A film of the quest giver's own: Bloodshot's 2D one, under another name.
        var example = Directory.EnumerateFiles(engine.FullName, "copper_relay.blood", SearchOption.AllDirectories).First(file => file.Contains("flagship", StringComparison.Ordinal));
        var code = (await File.ReadAllTextAsync(example, cancellation)).Replace("copper_relay", "my_relay", StringComparison.Ordinal);

        async Task<TodoOutput> MakeAsync(string film, string source)
        {
            var job = await run.Client.PostAsync(BloodshotPlugin.Render, new { film, width = 960, height = 540, scale = 1, from = 0, to = 3 }, [Zip(run.Outputs, film, source)], new JobOptions(MaxAttempts: 1), cancellation);
            return await job.ResultAsync(cancellation);
        }

        var made = await MakeAsync("my_relay", code);
        var video = new FileInfo(Path.Combine(run.Outputs.FullName, "film.mp4"));
        await run.Client.DownloadAsync(Assert.Single(made.Files), video, cancellation);
        run.Log($"The loot: {video.FullName}, {video.Length} bytes.");
        var broken = await Assert.ThrowsAsync<JobFailedException>(() => MakeAsync("my_relay", code.Replace("priv const PORT", "priv const PORT_IS_GONE", StringComparison.Ordinal)));

        Assert.Equal(".mp4", JobTools.ExtensionOf((await File.ReadAllBytesAsync(video.FullName, cancellation)).AsSpan(0, JobTools.HeadSize)));
        Assert.Contains("PORT", broken.Message);
        Assert.False(Directory.Exists(Path.Combine(engine.FullName, FilmTools.Film)));
    }

    private static FileInfo Zip(DirectoryInfo folder, string film, string code)
    {
        var zip = new FileInfo(Path.Combine(folder.FullName, $"{film}-{Guid.NewGuid():N}.zip"));
        using var archive = ZipFile.Open(zip.FullName, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry($"src/examples/studies/{film}.blood").Open());
        writer.Write(code);
        return zip;
    }
}
