using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Bloodshot;

/// <summary>
/// Microsoft's headers and libraries for C, which a film is built with on Windows. Their licence lets nobody hand them on, so the
/// engine's pack has a program in their place, xwin, which gets them from Microsoft into the engine's folder, as part of getting
/// the engine: nothing is installed on the machine. Who turns the plugin on is told of the licence first (<see cref="BloodshotPlugin.Unsafe"/>).
/// </summary>
internal sealed class MicrosoftLibraries : IEngineFinish
{
    public const string Licence = "https://go.microsoft.com/fwlink/?LinkId=2086102";

    private const string Folder = "microsoft", Downloads = "microsoft-downloads";

    private const int TailLines = 8;

    public static bool In(DirectoryInfo engine) => Headers(engine).Concat(Libraries(engine)).All(Directory.Exists);

    public static IEnumerable<string> Headers(DirectoryInfo engine) => ((string[])["crt/include", "sdk/include/ucrt", "sdk/include/um", "sdk/include/shared", "sdk/include/winrt"]).Select(path => At(engine, path));

    public static IEnumerable<string> Libraries(DirectoryInfo engine) => ((string[])["crt/lib/x86_64", "sdk/lib/ucrt/x86_64", "sdk/lib/um/x86_64"]).Select(path => At(engine, path));

    /// <summary>The command that gets them, for a person with an engine of their own.</summary>
    public static string Command(DirectoryInfo engine) => $"{Program(engine)} {string.Join(' ', Arguments(engine))}";

    public async Task FinishAsync(DirectoryInfo folder, CancellationToken cancellation)
    {
        var said = new Tail(TailLines);
        using var process = ChildProcesses.Start(Program(folder), Arguments(folder), folder.FullName, new Dictionary<string, string>(), said.Add);
        try { await process.WaitForExitAsync(cancellation); }
        catch (OperationCanceledException)
        {
            ChildProcesses.Stop(process);
            throw;
        }
        if (process.ExitCode != 0 || !In(folder)) throw new EngineException($"Microsoft's headers and libraries, which building a film needs, didn't come (exit code {ChildProcesses.ExitCode(process.ExitCode)}): {said}");
        var downloads = new DirectoryInfo(Path.Combine(folder.FullName, Downloads));
        if (downloads.Exists) downloads.Delete(recursive: true);
    }

    private static string Program(DirectoryInfo engine) => Path.Combine(engine.FullName, "xwin", "xwin.exe");

    private static string[] Arguments(DirectoryInfo engine) => ["--accept-license", "--arch", "x86_64", "--cache-dir", Path.Combine(engine.FullName, Downloads), "splat", "--output", Path.Combine(engine.FullName, Folder)];

    private static string At(DirectoryInfo engine, string path) => Path.Combine([engine.FullName, Folder, .. path.Split('/')]);
}
