namespace Taiverns.Worker.Plugins.Bloodshot;

/// <summary>
/// What builds a film and runs it, from the plugin's engine: one for each system, since each has a sandbox and a compiler's
/// surroundings of its own (CONTEXT.md, decision 88). A film's program always runs in the sandbox.
/// </summary>
internal interface IFilmTools
{
    /// <summary>Bloodshot's source in the engine, which a film is built with.</summary>
    DirectoryInfo Source { get; }

    /// <summary>Checks that the engine is whole and that this system lets the peon make its sandbox. Throws <see cref="Engines.EngineException"/>, saying why, where it isn't or doesn't.</summary>
    Task CheckAsync(CancellationToken cancellation);

    /// <summary>Builds the film of that name into its program, in the folder, and gives the compiler's exit code.</summary>
    Task<int> BuildAsync(FilmFolder folder, string film, Action<string> line, CancellationToken cancellation);

    /// <summary>Runs the film's program in the sandbox, which makes <see cref="FilmFolder.Video"/>, and gives its exit code.</summary>
    Task<int> RenderAsync(FilmFolder folder, FilmRequest request, FilmLight light, Action<string> line, CancellationToken cancellation);
}

/// <summary>How Bloodshot follows the light in a film's 3D scenes; both ways make the same picture.</summary>
internal enum FilmLight
{
    /// <summary>The fastest way the machine has: with the GPU's own ray tracing, where it has any.</summary>
    Fastest,

    /// <summary>On the GPU, without its ray tracing: slower, and it asks less of the GPU's driver.</summary>
    WithoutRayTracing,
}

/// <summary>What both systems' tools share: the names in the engine's folder, and how the compiler is asked.</summary>
internal static class FilmTools
{
    /// <summary>Where, in the engine's folder, a film is made, and where the compiler keeps what it compiled for the next one.</summary>
    public const string Film = "film", Cache = "cache";

    /// <summary>The name of a film's program, without Windows' .exe.</summary>
    public const string Program = "program";

    /// <summary>The tools in an engine's folder, which draw on that GPU alone: Bloodshot takes the first it meets that can trace rays, which may be the processor's own.</summary>
    public static IFilmTools Of(DirectoryInfo engine, Gpu? gpu, Logger log) =>
        OperatingSystem.IsWindows() ? new WindowsFilmTools(engine, gpu, log)
        : OperatingSystem.IsLinux() ? new LinuxFilmTools(engine, gpu)
        : throw new Engines.EngineException("Bloodshot films are made on Windows and Linux alone.");

    /// <summary>What a film's program finds in its environment, for the light to be followed so, and for Vulkan to have these drivers alone; all of them with none given.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Variables(FilmLight light, IReadOnlyList<string> vulkanDrivers)
    {
        if (light == FilmLight.WithoutRayTracing) yield return new("BLOODSHOT_TRACE", "wgpu");
        if (vulkanDrivers.Count > 0) yield return new("VK_DRIVER_FILES", string.Join(Path.PathSeparator, vulkanDrivers));
    }

    public static IReadOnlyList<string> BuildArguments(string film, string program) => ["build", $"bloodshot.{film}.main", "-o", program];
}
