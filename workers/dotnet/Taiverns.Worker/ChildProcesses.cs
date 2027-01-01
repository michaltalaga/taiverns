using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Taiverns.Worker;

/// <summary>
/// The programs a plugin starts beside the peon, such as an engine's own server (CONTEXT.md, decision 53), each ended when the
/// peon ends, however it ends: one left behind would hold the GPU and its memory, and the peon started again would find them
/// taken. On Windows each is put in a job object of the peon's, which Windows closes when the peon ends, and that ends the
/// job's processes. Elsewhere each is started by the system's shell (<see cref="Tie"/>), which ends it when its input, a pipe
/// from the peon that the peon never writes to, closes: the system closes it when the peon ends. Each one's output and errors
/// are handed on line by line, read as UTF-8, which a runtime's Python is told to write (<c>PythonRuntime</c>): Windows' own
/// default, its console's old code page, would garble every character past ASCII.
/// </summary>
internal static unsafe partial class ChildProcesses
{
    private static readonly Lazy<nint> Job = new(CreateJob);

    /// <summary>
    /// The shell's script for a program beside the peon, given as its arguments: the shell starts the program, with no input of
    /// its own, and beside it a watcher that reads the shell's input until it closes, then kills the program; when the program
    /// ends first, the shell ends the watcher, and ends with the program's exit code (128 and the signal's number, where a signal
    /// ended it). The watcher reads a copy of the input (3), since a program a script starts in the background reads nothing.
    /// Its lines are joined here, so that the script holds no carriage return however this file's lines end.
    /// </summary>
    internal static readonly string Tie = string.Join('\n',
        "exec 3<&0",
        "\"$@\" </dev/null 3<&- &",
        "program=$!",
        "{ while read -r line <&3; do :; done; kill -KILL \"$program\" 2>/dev/null; } &",
        "watcher=$!",
        "exec 3<&-",
        "wait \"$program\"",
        "status=$?",
        "kill \"$watcher\" 2>/dev/null",
        "exit \"$status\"");

    /// <summary>
    /// Starts <paramref name="file"/> with <paramref name="arguments"/> in <paramref name="folder"/>, with <paramref name="environment"/>
    /// over the peon's own, and ties it to the peon. Its output and errors go, line by line, to <paramref name="line"/>.
    /// </summary>
    public static Process Start(string file, IEnumerable<string> arguments, string folder, IReadOnlyDictionary<string, string> environment, Action<string> line)
    {
        var windows = OperatingSystem.IsWindows();
        var info = new ProcessStartInfo(windows ? file : "/bin/sh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = folder };
        if (!windows) foreach (var argument in (string[])["-c", Tie, "taiverns-child", file]) info.ArgumentList.Add(argument);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (key, value) in environment) info.Environment[key] = value;
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, said) => { if (said.Data is not null) line(said.Data); };
        process.ErrorDataReceived += (_, said) => { if (said.Data is not null) line(said.Data); };
        process.Start();
        if (windows && Job.Value != 0) AssignProcessToJobObject(Job.Value, process.Handle);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>
    /// Has a program on Windows, and what it starts from now on, give way to the others: one that takes every core, as a compiler does, slows
    /// neither the person at the machine nor the peon's own word to the server that it is still there.
    /// </summary>
    public static void GiveWay(Process process)
    {
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            // It ended meanwhile.
        }
    }

    /// <summary>Ends the process and what it started, if it still runs, and waits a little for it to be gone.</summary>
    public static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(10_000);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            // It ended meanwhile.
        }
    }

    /// <summary>Whether a program ended by crashing rather than by an error of its own, which exits with a small number: on Windows by an NTSTATUS, elsewhere by a signal.</summary>
    public static bool Crashed(int exitCode) => OperatingSystem.IsWindows() ? exitCode < 0 : exitCode > 128;

    /// <summary>
    /// A process's exit code as its system words a crash: on Windows an NTSTATUS in hex, elsewhere the signal that ended it,
    /// which the shell gives as 128 and its number; each with what the common ones mean.
    /// </summary>
    public static string ExitCode(int code) => ExitCode(code, OperatingSystem.IsWindows());

    internal static string ExitCode(int code, bool windows) => windows && code < 0
        ? $"0x{code:X8}" + unchecked((uint)code) switch { 0xC0000005 => ", an access violation", 0xC0000409 => ", stopped by a failed check", 0xC00000FD => ", a stack overflow", 0xC0000135 => ", a DLL it needs is missing", _ => "" }
        : !windows && code is > 128 and < 128 + 65
            ? $"{code}, ended by signal {code - 128}" + (code - 128) switch { 6 => ", stopped by a failed check", 9 => ", killed", 11 => ", a segmentation fault", 15 => ", asked to end", _ => "" }
            : code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static nint CreateJob()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var job = CreateJobObject(0, null);
        if (job == 0) return 0;
        var limits = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = KillOnJobClose } };
        if (!SetInformationJobObject(job, ExtendedLimitInformation, &limits, (uint)sizeof(JobObjectExtendedLimitInformation))) return 0;
        // Held open while the peon lives: Windows closes it when the peon ends, and that ends the job's processes.
        return job;
    }

    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, JobObjectExtendedLimitInformation* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);
}
