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
public sealed class BloodshotPlugin : IEngineCheckWithoutGpu, IUpdatedEngine
{
    public const string Render = "video.render";

    private const string Building = "building", Rendering = "rendering";

    /// <summary>Where the engine is packed and released, with each version of Bloodshot (CONTEXT.md, decision 89).</summary>
    private const string Releases = "https://github.com/michaltalaga/bloodshot-engine/releases/";

    /// <summary>How the packs this plugin knows are laid out and run: another layout is for another version of it.</summary>
    private const int Layout = 1;

    private const string WindowsPack = "bloodshot-windows-x64.zip", LinuxPack = "bloodshot-linux-x64.tar.gz";

    /// <summary>The file in Bloodshot's source, as packed, that says its version.</summary>
    internal const string VersionFile = "VERSION";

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

    private static readonly PublishedEngine Shipped = ReadBuiltWith();

    private IFilmTools? tools;
    private DirectoryInfo? engine;
    private Logger log = (_, _) => { };

    public BloodshotPlugin() { }

    /// <summary>A plugin with its tools as given, which works in <paramref name="engine"/>: for tests.</summary>
    internal BloodshotPlugin(IFilmTools tools, DirectoryInfo engine) => (this.tools, this.engine) = (tools, engine);

    /// <summary>
    /// The engine's release as a repository of its own packs it: Bloodshot's source, Blood's compiler, and all that building and running a film
    /// takes. Null for one laid out in a way this plugin doesn't know, or that lacks a pack.
    /// </summary>
    public EngineRelease? ReleaseOf(PublishedEngine published)
    {
        EngineBuild Build(EngineOs os, PublishedFile pack, IEngineFinish? finish = null) =>
            new("vulkan", "Vulkan", new Platform(os, Architecture.X64), EngineBackend.Vulkan, [new EngineArchive(new Uri($"{Releases}download/{published.Tag}/{pack.Name}"), pack.Sha256, pack.Size)], Finish: finish);
        return published.Layout == Layout && published.File(WindowsPack) is { } windows && published.File(LinuxPack) is { } linux
            ? new("Bloodshot", published.Tag, published.Version, [Build(EngineOs.Windows, windows, new MicrosoftLibraries()), Build(EngineOs.Linux, linux)])
            : null;
    }

    public Uri NewestRelease { get; } = new($"{Releases}latest/download/release.json");

    public PublishedEngine BuiltWith => Shipped;

    public string Version => "0.1.0";

    public IReadOnlyList<string> Kinds => [Render];

    public IReadOnlyList<FileRole> Roles => [];

    public IReadOnlySet<string>? InputKeys(string kind) => kind == Render ? FilmRequest.InputKeys : null;

    public EngineRelease Release => ReleaseOf(BuiltWith) ?? throw new InvalidOperationException("The bloodshot plugin can't use the release it was built with.");

    public string Unsafe =>
        "A Bloodshot film isn't a picture or a sound but a program, so whoever posts a film quest has their own code run on this computer. " +
        "The film runs in a sandbox, with no internet and without access to your files, but no sandbox is perfect" +
        (OperatingSystem.IsWindows() ? $", and its code is compiled outside it. Turning this on also downloads Microsoft's C headers and libraries, and accepts their licence: {MicrosoftLibraries.Licence}" : "") + ".";

    public bool CanRunOn(Machine machine) => machine.Gpus.Any(gpu => gpu.Backends.Contains("vulkan"));

    public string WhyNotOn(Machine machine) => CanRunOn(machine) ? "" : "it needs a GPU that runs Vulkan: a film in 3D takes far too long without one";

    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log)
    {
        CheckWithoutGpu(folder);
        (engine, tools, this.log) = (folder, FilmTools.Of(folder, gpu, log), log);
        return new LoadedEngine(null, VersionIn(tools), gpu is null ? [] : [new EngineDevice(gpu.Name, gpu.Name)]);
    }

    public void CheckWithoutGpu(DirectoryInfo folder)
    {
        using var timeout = new CancellationTokenSource(CheckTime);
        try { FilmTools.Of(folder, null, log).CheckAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new EngineException($"{Release.Engine}'s tools didn't answer within {CheckTime.TotalMinutes} minutes."); }
    }

    /// <summary>The version of Bloodshot an engine holds, as its pack says.</summary>
    private static string VersionIn(IFilmTools tools)
    {
        try { return File.ReadAllText(Path.Combine(tools.Source.FullName, VersionFile)).Trim(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new EngineException($"The engine doesn't say which Bloodshot it holds: {error.Message}"); }
    }

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation) => throw new PluginException($"{Render} runs without a model.", "invalidInput");

    public void Unload() { }

    public Task<JobResult> RunAsync(Job job, IJobContext context) => job.RunEachAsync(context, (todo, own) => RunAsync(job, todo, own));

    private async Task<TodoResult> RunAsync(Job job, Todo todo, IJobContext context)
    {
        if (tools is not { } made || engine is not { } home) throw new PluginException($"{Release.Engine} isn't ready: the plugin checks its engine before it takes jobs.");
        var request = FilmRequest.Parse(todo.Input);
        var bloodshot = VersionIn(made);
        if (request.Version is { } version && version != bloodshot) throw new PluginException($"The film is for Bloodshot {version}, and this peon has {bloodshot}.", "wrongVersion");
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
            return new TodoResult(Output(film, stages), [video], Parameters: request.Parameters(bloodshot));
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

    /// <summary>
    /// A film whose program crashes is made once more without the GPU's ray tracing, which some drivers crash in. Where that fails too, the crash
    /// is what the failure tells of: not every film can be made that way.
    /// </summary>
    private async Task<MadeFilm> RenderAsync(IFilmTools made, FilmFolder folder, FilmRequest request, int attempt, IJobContext context)
    {
        var run = await RunAsync(made, folder, request, FilmLight.Fastest, context);
        if (run.Film is null && run.Crashed)
        {
            log($"{request.Film} crashed{run.Where}. Making it once more, without the GPU's ray tracing.", Tone.Warning);
            if ((await RunAsync(made, folder, request, FilmLight.WithoutRayTracing, context)).Film is { } film) return film;
        }
        return run.Film ?? throw Failure(request.Film, run, attempt);
    }

    private async Task<FilmRun> RunAsync(IFilmTools made, FilmFolder folder, FilmRequest request, FilmLight light, IJobContext context)
    {
        var said = new Tail(FilmTailLines);
        var libraries = new List<string>();
        var crashed = false;
        MadeFilm? film = null;
        var exitCode = await made.RenderAsync(folder, request, light, line =>
        {
            if (FilmLines.Progress(line) is var (done, all))
            {
                context.Report(new Progress(Rendering, done, all));
                return;
            }
            film = FilmLines.Made(line) ?? film;
            crashed |= FilmLines.Crash(line);
            var plain = Plain(line);
            log($"Bloodshot: {plain}");
            if (!FilmLines.Call(plain, out var library)) said.Add(plain);
            else if (library is not null && !libraries.Contains(library)) libraries.Add(library);
        }, context.Cancellation);
        return new FilmRun(exitCode, crashed || ChildProcesses.Crashed(exitCode), said.Lines, libraries, exitCode == 0 && folder.MadeVideo() is not null ? film : null);
    }

    /// <summary>
    /// A failed film as the todo's failure. Running out of memory may not happen on a peon with more, so another may try; a program
    /// that crashed may have met a fault of the GPU's driver, so it is tried again once. Any other failure is the film's own.
    /// </summary>
    internal static PluginException Failure(string film, FilmRun run, int attempt)
    {
        var said = run.Said.Count > 0 ? $" Its last lines: {string.Join(" | ", run.Said)}" : "";
        var code = ChildProcesses.ExitCode(run.ExitCode);
        if (OutOfMemory.Says(string.Join('\n', run.Said))) return new PluginException($"The film {film} failed (exit code {code}). (not enough free GPU memory or RAM for this film on this peon){said}", "outOfMemory", retryable: true);
        if (run.Crashed) return new PluginException($"The film {film} crashed{run.Where} (exit code {code}), and couldn't be made without the GPU's ray tracing either. A newer driver for the peon's GPU may help.{said}", "engineCrashed", retryable: attempt < 2);
        return new PluginException((run.ExitCode == 0 ? $"The film {film} made no MP4." : $"The film {film} failed (exit code {code}).") + said, "generationFailed");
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

    private static PublishedEngine ReadBuiltWith()
    {
        using var json = typeof(BloodshotPlugin).Assembly.GetManifestResourceStream("Taiverns.Worker.Plugins.Bloodshot.release.json") ?? throw new InvalidOperationException("The worker lacks the bloodshot plugin's release.json.");
        return JsonSerializer.Deserialize<PublishedEngine>(json, Wire.Json) ?? throw new InvalidDataException("The bloodshot plugin's release.json is empty.");
    }
}
