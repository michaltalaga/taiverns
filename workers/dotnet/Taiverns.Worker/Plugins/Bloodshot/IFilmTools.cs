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
    Task<int> RenderAsync(FilmFolder folder, FilmRequest request, Action<string> line, CancellationToken cancellation);
}

/// <summary>What both systems' tools share: the names in the engine's folder, and how the compiler is asked.</summary>
internal static class FilmTools
{
    /// <summary>Where, in the engine's folder, a film is made, and where the compiler keeps what it compiled for the next one.</summary>
    public const string Film = "film", Cache = "cache";

    /// <summary>The name of a film's program, without Windows' .exe.</summary>
    public const string Program = "program";

    public static IFilmTools Of(DirectoryInfo engine) =>
        OperatingSystem.IsWindows() ? new WindowsFilmTools(engine)
        : OperatingSystem.IsLinux() ? new LinuxFilmTools(engine)
        : throw new Engines.EngineException("Bloodshot films are made on Windows and Linux alone.");

    public static IReadOnlyList<string> BuildArguments(string film, string program) => ["build", $"bloodshot.{film}.main", "-o", program];
}
