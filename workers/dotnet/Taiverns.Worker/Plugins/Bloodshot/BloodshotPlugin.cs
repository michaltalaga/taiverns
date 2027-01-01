using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Bloodshot;

/// <summary>
/// Bloodshot, which makes films from code (DESIGN.md, "The first plugins"; CONTEXT.md, decision 88): a film is a program in the
/// language Blood, which draws each frame and plays each sound. <c>video.render</c> takes a film's code with its pictures and
/// sounds, builds its program with the engine's compilers and runs it (<see cref="IFilmTools"/>), which hands back an MP4. The
/// program is the quest giver's, so it runs in a sandbox, and the plugin is unsafe (<see cref="IPlugin.Unsafe"/>). It runs no model.
/// </summary>
public sealed class BloodshotPlugin : IEngineCheckWithoutGpu
{
    public const string Render = "video.render";

    private const string Building = "building", Rendering = "rendering";

    private const string Downloads = "https://github.com/michaltalaga/bloodshot-engine/releases/download/";

    /// <summary>How many of the compiler's last lines a failed build is told with: its errors point at the film's code.</summary>
    private const int BuildTailLines = 60;

    /// <summary>How many of a film's own last lines say why it failed.</summary>
    private const int FilmTailLines = 12;

    /// <summary>The longest line kept of what a film's program says.</summary>
    private const int MostLineLength = 500;

    /// <summary>How much the compiler may keep of what it compiled, for films like those before: past it, all of it goes.</summary>
    private const long MostCacheBytes = 4L << 30;

    /// <summary>How long the check of the engine may take.</summary>
    private static readonly TimeSpan CheckTime = TimeSpan.FromMinutes(2);

    private static readonly PinnedRelease Pinned = ReadPinned();

    private IFilmTools? tools;
    private DirectoryInfo? engine;
    private Logger log = (_, _) => { };

    public BloodshotPlugin() { }

    /// <summary>A plugin with its tools as given, which works in <paramref name="engine"/>: for tests.</summary>
    internal BloodshotPlugin(IFilmTools tools, DirectoryInfo engine) => (this.tools, this.engine) = (tools, engine);

    /// <summary>The release, which a repository of its own packs (CONTEXT.md, decision 88): Bloodshot's source, Blood's compiler, and all that building and running a film takes.</summary>
    public static EngineRelease PinnedEngine { get; } = new("Bloodshot", Pinned.Tag, Pinned.Bloodshot,
    [
        Build(EngineOs.Windows, "bloodshot-windows-x64.zip", new MicrosoftLibraries()),
        Build(EngineOs.Linux, "bloodshot-linux-x64.tar.gz"),
    ]);

    public string Version => "0.1.0";

    public IReadOnlyList<string> Kinds => [Render];

    public IReadOnlyList<FileRole> Roles => [];

    public IReadOnlySet<string>? InputKeys(string kind) => kind == Render ? FilmRequest.InputKeys : null;

    public EngineRelease Release => PinnedEngine;

    public string Unsafe =>
        "A Bloodshot film isn't a picture or a sound but a program, so whoever posts a film quest has their own code run on this computer. " +
        "The film runs in a sandbox, with no internet and without access to your files, but no sandbox is perfect" +
        (OperatingSystem.IsWindows() ? $", and its code is compiled outside it. Turning this on also downloads Microsoft's C headers and libraries, and accepts their licence: {MicrosoftLibraries.Licence}" : "") + ".";

    public bool CanRunOn(Machine machine) => machine.Gpus.Any(gpu => gpu.Backends.Contains("vulkan"));

    public string WhyNotOn(Machine machine) => CanRunOn(machine) ? "" : "it needs a GPU that runs Vulkan: a film in 3D takes far too long without one";

    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log)
    {
        CheckWithoutGpu(folder);
        (engine, tools, this.log) = (folder, FilmTools.Of(folder), log);
        return new LoadedEngine(null, Pinned.Bloodshot, gpu is null ? [] : [new EngineDevice(gpu.Name, gpu.Name)]);
    }

    public void CheckWithoutGpu(DirectoryInfo folder)
    {
        using var timeout = new CancellationTokenSource(CheckTime);
        try { FilmTools.Of(folder).CheckAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new EngineException($"{Release.Engine}'s tools didn't answer within {CheckTime.TotalMinutes} minutes."); }
    }

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation) => throw new PluginException($"{Render} runs without a model.", "invalidInput");

    public void Unload() { }

    public Task<JobResult> RunAsync(Job job, IJobContext context) => job.RunEachAsync(context, (todo, own) => RunAsync(job, todo, own));

    private async Task<TodoResult> RunAsync(Job job, Todo todo, IJobContext context)
    {
        if (tools is not { } made || engine is not { } home) throw new PluginException($"{Release.Engine} isn't ready: the plugin checks its engine before it takes jobs.");
        var request = FilmRequest.Parse(todo.Input);
        if (request.Version is { } version && version != Pinned.Bloodshot) throw new PluginException($"The film is for Bloodshot {version}, and this peon has {Pinned.Bloodshot}.", "wrongVersion");
        if (todo.Files.Count > 1) throw Fields.Invalid($"{Render} takes one zip, as the todo's only file; it has {todo.Files.Count}.");
        var folder = new FilmFolder(new DirectoryInfo(Path.Combine(home.FullName, FilmTools.Film)));
        var stages = new StageClock();
        try
        {
            stages.Begin(Building);
            context.Report(new Progress(Building));
            await Task.Run(() => folder.Fill(made.Source, todo.Files.SingleOrDefault(), context.Cancellation), context.Cancellation);
            await BuildAsync(made, folder, request, context.Cancellation);
            stages.Begin(Rendering);
            context.Report(new Progress(Rendering));
            var film = await RenderAsync(made, folder, request, job.Attempt, context);
            stages.End();
            var video = folder.Video.CopyTo(Path.Combine(context.WorkDirectory.FullName, FilmFolder.VideoName), overwrite: true);
            return new TodoResult(Output(film, stages), [video], Parameters: request.Parameters(Pinned.Bloodshot));
        }
        finally
        {
            folder.Clear();
            TrimCache(home);
        }
    }

    private async Task BuildAsync(IFilmTools made, FilmFolder folder, FilmRequest request, CancellationToken cancellation)
    {
        var said = new Tail(BuildTailLines);
        var exitCode = await made.BuildAsync(folder, request.Film, line => said.Add(Plain(line)), cancellation);
        if (exitCode != 0) throw new PluginException($"The film {request.Film} didn't build (exit code {ChildProcesses.ExitCode(exitCode)}): {string.Join('\n', said.Lines)}", "buildFailed");
    }

    private async Task<MadeFilm> RenderAsync(IFilmTools made, FilmFolder folder, FilmRequest request, int attempt, IJobContext context)
    {
        var said = new Tail(FilmTailLines);
        MadeFilm? film = null;
        var exitCode = await made.RenderAsync(folder, request, line =>
        {
            if (FilmLines.Progress(line) is var (done, all))
            {
                context.Report(new Progress(Rendering, done, all));
                return;
            }
            film = FilmLines.Made(line) ?? film;
            var plain = Plain(line);
            log($"Bloodshot: {plain}");
            said.Add(plain);
        }, context.Cancellation);
        if (exitCode == 0 && film is not null && folder.MadeVideo() is not null) return film;
        throw Failure(request.Film, exitCode, said.Lines, attempt);
    }

    /// <summary>
    /// A failed film as the todo's failure. Running out of memory may not happen on a peon with more, so another may try; a program
    /// that crashed may have met a fault of the GPU's driver, so it is tried again once. Any other failure is the film's own.
    /// </summary>
    internal static PluginException Failure(string film, int exitCode, IReadOnlyList<string> tail, int attempt)
    {
        var said = tail.Count > 0 ? $" Its last lines: {string.Join(" | ", tail)}" : "";
        var what = exitCode == 0 ? $"The film {film} made no MP4." : $"The film {film} failed (exit code {ChildProcesses.ExitCode(exitCode)}).";
        if (OutOfMemory.Says(string.Join('\n', tail))) return new PluginException($"{what} (not enough free GPU memory or RAM for this film on this peon){said}", "outOfMemory", retryable: true);
        if (ChildProcesses.Crashed(exitCode)) return new PluginException(what + said, "engineCrashed", retryable: attempt < 2);
        return new PluginException(what + said, "generationFailed");
    }

    private static JsonObject Output(MadeFilm film, StageClock stages) => new()
    {
        ["width"] = film.Width,
        ["height"] = film.Height,
        ["fps"] = film.Fps,
        ["frames"] = film.Frames,
        ["seconds"] = Math.Round(film.Seconds, 3),
        ["stages"] = new JsonArray([.. stages.Timed.Select(timed => (JsonNode)new JsonObject { ["stage"] = timed.Stage, ["seconds"] = Math.Round(timed.Seconds, 2) })]),
    };

    /// <summary>A line as a film's program says it, without what a terminal would take as a command, and cut where it is very long: what it says is the quest giver's.</summary>
    private static string Plain(string line) => string.Concat(line.Take(MostLineLength).Select(character => char.IsControl(character) ? ' ' : character));

    /// <summary>Takes away what the compiler kept once it is too much: the next film is built from the start.</summary>
    private void TrimCache(DirectoryInfo home)
    {
        var cache = new DirectoryInfo(Path.Combine(home.FullName, FilmTools.Cache));
        try
        {
            if (cache.Exists && cache.EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length) > MostCacheBytes) cache.Delete(recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { log($"What the compiler keeps, in {cache.FullName}, couldn't be taken away: {error.Message}", Tone.Warning); }
    }

    private static EngineBuild Build(EngineOs os, string file, IEngineFinish? finish = null)
    {
        var pinned = Pinned.Files.Single(found => found.Name == file);
        return new("vulkan", "Vulkan", new Platform(os, Architecture.X64), EngineBackend.Vulkan, [new EngineArchive(new Uri($"{Downloads}{Pinned.Tag}/{file}"), pinned.Sha256, pinned.Size)], Finish: finish);
    }

    private static PinnedRelease ReadPinned()
    {
        using var json = typeof(BloodshotPlugin).Assembly.GetManifestResourceStream("Taiverns.Worker.Plugins.Bloodshot.release.json") ?? throw new InvalidOperationException("The worker lacks the bloodshot plugin's release.json.");
        return JsonSerializer.Deserialize<PinnedRelease>(json, Wire.Json) ?? throw new InvalidDataException("The bloodshot plugin's release.json is empty.");
    }

    /// <summary>The release as <c>release.json</c> has it: its tag, the version of Bloodshot in it, and its files.</summary>
    private sealed record PinnedRelease(string Tag, string Bloodshot, IReadOnlyList<PinnedFile> Files);

    private sealed record PinnedFile(string Name, string Sha256, long Size);
}
