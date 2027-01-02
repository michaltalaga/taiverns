using Taiverns.Worker.Engines;
using Taiverns.Worker.Sandboxes;

namespace Taiverns.Worker.Plugins.Bloodshot;

/// <summary>
/// The tools on Linux, whose engine is a whole small system (<c>linux.Dockerfile</c> in the engine's repository): a film is built
/// and run in it, each time in the sandbox, so that the machine needs nothing installed.
/// </summary>
internal sealed class LinuxFilmTools(DirectoryInfo engine, Gpu? gpu) : IFilmTools
{
    private const int TailLines = 6;

    // Paths in the engine's system, where the two folders are empty until they are shared.
    private const string FilmAt = "/" + FilmTools.Film, CacheAt = "/" + FilmTools.Cache, SourceAt = $"{FilmAt}/{FilmFolder.SourceName}", ProgramAt = $"{FilmAt}/{FilmTools.Program}", Compiler = "/opt/blood/blood";

    private static readonly Dictionary<string, string> Environment = new()
    {
        ["HOME"] = "/tmp",
        ["LANG"] = "C.UTF-8",
        ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
    };

    private readonly Bubblewrap sandbox = new(engine);

    /// <summary>NVIDIA's driver for an NVIDIA GPU; for another, all those of the engine's system.</summary>
    private IReadOnlyList<string> VulkanDrivers => gpu?.Uuid is not null && Bubblewrap.NvidiaDriver is { } driver ? [driver] : [];

    public DirectoryInfo Source { get; } = new(Path.Combine(engine.FullName, "opt", "bloodshot"));

    public async Task CheckAsync(CancellationToken cancellation)
    {
        if (!Source.Exists || !File.Exists(Path.Combine(engine.FullName, Compiler[1..]))) throw new EngineException($"{engine.FullName} has no Bloodshot with its compiler: it isn't a build of the plugin's engine.");
        var said = new Tail(TailLines);
        var exitCode = await sandbox.RunAsync(Compiler, ["--version"], "/", [], Environment, said.Add, cancellation);
        if (exitCode != 0) throw new EngineException($"This system doesn't let the peon make a sandbox, which films only run in ({said}). Where AppArmor keeps programs from it, as on Ubuntu 24.04, sudo sysctl kernel.apparmor_restrict_unprivileged_userns=0 lets them; in Docker, a container started with --security-opt seccomp=unconfined --security-opt apparmor=unconfined may.");
    }

    public Task<int> BuildAsync(FilmFolder folder, string film, Action<string> line, CancellationToken cancellation)
    {
        var cache = engine.CreateSubdirectory(FilmTools.Cache);
        var environment = new Dictionary<string, string>(Environment) { ["BLOOD_CC"] = "/usr/local/bin/film-cc", ["BLOOD_STD_STORE"] = "/opt/blood/std-store", ["BLOOD_CACHE_DIR"] = CacheAt };
        return sandbox.RunAsync(Compiler, FilmTools.BuildArguments(film, ProgramAt), SourceAt, [new(folder.Root, FilmAt), new(cache, CacheAt)], environment, line, cancellation);
    }

    public Task<int> RenderAsync(FilmFolder folder, FilmRequest request, FilmLight light, Action<string> line, CancellationToken cancellation)
    {
        var environment = new Dictionary<string, string>(Environment.Concat(FilmTools.Variables(light, VulkanDrivers))) { ["FONTCONFIG_FILE"] = $"{SourceAt}/scripts/fonts-linux.conf" };
        return sandbox.RunAsync(ProgramAt, request.Arguments($"{FilmAt}/{FilmFolder.VideoName}"), SourceAt, [new(folder.Root, FilmAt), new(null, CacheAt)], environment, line, cancellation);
    }
}
