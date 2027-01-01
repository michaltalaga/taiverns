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

    /// <summary>The processor films are built for, as xwin names it.</summary>
    private const string Processor = "x86_64";

    private const int TailLines = 8;

    public static bool In(DirectoryInfo engine) => Headers(engine).Concat(Libraries(engine)).All(Directory.Exists);

    public static IEnumerable<string> Headers(DirectoryInfo engine) => [Path.Combine(C(engine), "include"), .. ((string[])["ucrt", "um", "shared", "winrt"]).Select(part => Path.Combine(WindowsHeaders(engine), part))];

    public static IEnumerable<string> Libraries(DirectoryInfo engine) => [Path.Combine(C(engine), "lib", Processor), .. ((string[])["ucrt", "um"]).Select(part => Path.Combine(WindowsLibraries(engine), part, Processor))];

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

    /// <summary>
    /// In xwin's own layout it makes symbolic links, which Windows lets only an administrator make, or a person whose Windows is in
    /// Developer Mode. In Visual Studio's (<c>--use-winsysroot-style</c>) it makes none.
    /// </summary>
    private static string[] Arguments(DirectoryInfo engine) => ["--accept-license", "--arch", Processor, "--cache-dir", Path.Combine(engine.FullName, Downloads), "splat", "--use-winsysroot-style", "--disable-symlinks", "--output", Path.Combine(engine.FullName, Folder)];

    private static string C(DirectoryInfo engine) => Versioned(engine, "VC/Tools/MSVC", "crt");

    private static string WindowsHeaders(DirectoryInfo engine) => Versioned(engine, "Windows Kits/10/Include", "sdk/include");

    private static string WindowsLibraries(DirectoryInfo engine) => Versioned(engine, "Windows Kits/10/Lib", "sdk/lib");

    /// <summary>The folder of the one version under a path, or where peons before 0.5.32 had it, in xwin's own layout, for an engine one of them got.</summary>
    private static string Versioned(DirectoryInfo engine, string path, string inXwinsLayout)
    {
        var versions = new DirectoryInfo(At(engine, path));
        return versions.Exists && versions.EnumerateDirectories().FirstOrDefault() is { } version ? version.FullName : At(engine, inXwinsLayout);
    }

    private static string At(DirectoryInfo engine, string path) => Path.Combine([engine.FullName, Folder, .. path.Split('/')]);
}
