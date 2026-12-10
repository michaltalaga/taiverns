using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Taiverns.Worker;

/// <summary>
/// The programs a plugin starts beside the peon, such as an engine's own server (CONTEXT.md, decision 52). On Windows each is
/// put in a job object of the peon's that ends them when the peon ends, however it ends: one left behind would hold the GPU
/// and its memory, and the peon started again would find them taken. Each one's output and errors are handed on line by line.
/// </summary>
internal static unsafe partial class ChildProcesses
{
    private static readonly Lazy<nint> Job = new(CreateJob);

    /// <summary>
    /// Starts <paramref name="file"/> with <paramref name="arguments"/> in <paramref name="folder"/>, with <paramref name="environment"/>
    /// over the peon's own, and ties it to the peon. Its output and errors go, line by line, to <paramref name="line"/>.
    /// </summary>
    public static Process Start(string file, IEnumerable<string> arguments, string folder, IReadOnlyDictionary<string, string> environment, Action<string> line)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = folder };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (key, value) in environment) info.Environment[key] = value;
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, said) => { if (said.Data is not null) line(said.Data); };
        process.ErrorDataReceived += (_, said) => { if (said.Data is not null) line(said.Data); };
        process.Start();
        if (OperatingSystem.IsWindows() && Job.Value != 0) AssignProcessToJobObject(Job.Value, process.Handle);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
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

    /// <summary>A process's exit code as Windows words a crash: an NTSTATUS in hex, with what the common ones mean.</summary>
    public static string ExitCode(int code) => code < 0
        ? $"0x{code:X8}" + unchecked((uint)code) switch { 0xC0000005 => ", an access violation", 0xC0000409 => ", stopped by a failed check", 0xC00000FD => ", a stack overflow", 0xC0000135 => ", a DLL it needs is missing", _ => "" }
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
