using System.Runtime.InteropServices;

namespace Taiverns.Worker;

/// <summary>
/// Ends this process at once, as a kill does, but with its exit code: the system takes back its memory, its GPU's included,
/// without the native libraries it loaded freeing what they hold first. A peon's engines with a model loaded took longer to
/// do that than its watchdog waits for it to end (CONTEXT.md, decision 81). An ordinary end is kept where the process may have
/// changed its terminal's settings, which only it puts back: where its input is a terminal, other than on Windows.
/// </summary>
internal static partial class ProcessEnd
{
    /// <summary>Ends the process at once, where it can; elsewhere returns, and the process ends as usual.</summary>
    public static void AtOnce(int exitCode)
    {
        var windows = OperatingSystem.IsWindows();
        if (!windows && !Console.IsInputRedirected) return;
        Console.Out.Flush();
        Console.Error.Flush();
        if (windows) TerminateProcess(GetCurrentProcess(), unchecked((uint)exitCode));
        else Exit(exitCode);
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint exitCode);

    [LibraryImport("libc", EntryPoint = "_exit")]
    private static partial void Exit(int status);
}
