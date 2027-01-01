using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Taiverns.Worker.Sandboxes;

/// <summary>
/// Windows' own sandbox, an AppContainer, for programs the peon didn't make (CONTEXT.md, decision 88): what runs in it reaches no
/// network, this machine's own included, sees no other program, and reads and writes only the folders it is given
/// (<see cref="Allow"/>), a temp folder of its own, and what Windows lets every app read. Each program is in a job object from its
/// start, closed when it ends, when it is cancelled and when the peon ends, which ends whatever it started, and gives way to the machine's other programs (<see cref="ChildProcesses.GiveWay"/>). Disposing of the
/// sandbox deletes its temp folder.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class AppContainer : IDisposable
{
    /// <summary>How often a cancel is looked for while a program runs, in milliseconds.</summary>
    private const uint CancelCheckMs = 200;

    private readonly string name;
    private readonly nint sid;

    /// <param name="name">What Windows knows the sandbox by: the same name is the same sandbox, with the folders given to it before.</param>
    public AppContainer(string name)
    {
        this.name = name;
        var made = CreateAppContainerProfile(name, name, name, 0, 0, out sid);
        if (made == AlreadyExists) made = DeriveAppContainerSidFromAppContainerName(name, out sid);
        Marshal.ThrowExceptionForHR(made);
    }

    /// <summary>Lets what runs in the sandbox into a folder, with all that is in it.</summary>
    public void Allow(DirectoryInfo folder, FileSystemRights rights)
    {
        var security = folder.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    /// <summary>
    /// Runs a program in the sandbox, in <paramref name="folder"/>, with <paramref name="environment"/> alone, nothing of the peon's own,
    /// and gives its exit code. Its output and errors go, line by line, to <paramref name="line"/>, read as UTF-8.
    /// </summary>
    public Task<int> RunAsync(string file, IReadOnlyList<string> arguments, string folder, IReadOnlyDictionary<string, string> environment, Action<string> line, CancellationToken cancellation) =>
        Task.Run(() => Run(file, arguments, folder, environment, line, cancellation), CancellationToken.None);

    private int Run(string file, IReadOnlyList<string> arguments, string folder, IReadOnlyDictionary<string, string> environment, Action<string> line, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var job = CreateJobObject(0, null);
        Check(job != 0);
        nint process = 0;
        Thread? reader = null;
        try
        {
            var limits = new JobObjectExtendedLimitInformation { LimitFlags = KillOnJobClose };
            Check(SetInformationJobObject(job, ExtendedLimitInformation, &limits, (uint)sizeof(JobObjectExtendedLimitInformation)));
            (process, var output) = Start(file, arguments, folder, environment, job);
            reader = new Thread(() => Read(output, line)) { IsBackground = true };
            reader.Start();
            while (WaitForSingleObject(process, CancelCheckMs) == WaitTimeout) cancellation.ThrowIfCancellationRequested();
            Check(GetExitCodeProcess(process, out var code));
            return unchecked((int)code);
        }
        finally
        {
            // Ends what still runs in it, which closes the last of the pipe's ends, and so the reader.
            CloseHandle(job);
            reader?.Join();
            if (process != 0) CloseHandle(process);
        }
    }

    /// <summary>Starts the program in the sandbox and in <paramref name="job"/>, and gives its process, and the end its output is read from.</summary>
    private (nint Process, SafeFileHandle Output) Start(string file, IReadOnlyList<string> arguments, string folder, IReadOnlyDictionary<string, string> environment, nint job)
    {
        var inherit = new SecurityAttributes { Length = sizeof(SecurityAttributes), InheritHandle = 1 };
        Check(CreatePipe(out var read, out var write, &inherit, 0));
        var output = new SafeFileHandle(read, ownsHandle: true);
        nuint size = 0;
        InitializeProcThreadAttributeList(0, AttributeCount, 0, ref size);
        var attributes = (nint)NativeMemory.AllocZeroed(size);
        var listed = false;
        try
        {
            Check(SetHandleInformation(read, HandleFlagInherit, 0));
            Check(listed = InitializeProcThreadAttributeList(attributes, AttributeCount, 0, ref size));
            var capabilities = new SecurityCapabilities { AppContainerSid = sid };
            Check(UpdateProcThreadAttribute(attributes, 0, AttributeSecurityCapabilities, &capabilities, (nuint)sizeof(SecurityCapabilities), 0, 0));
            Check(UpdateProcThreadAttribute(attributes, 0, AttributeHandleList, &write, (nuint)sizeof(nint), 0, 0));
            Check(UpdateProcThreadAttribute(attributes, 0, AttributeJobList, &job, (nuint)sizeof(nint), 0, 0));
            var startup = new StartupInfoEx { Size = sizeof(StartupInfoEx), Flags = UseStdHandles, Output = write, Error = write, Attributes = attributes };
            ProcessInformation process;
            fixed (char* command = WindowsCommandLine.Of(arguments.Prepend(file)) + "\0")
            fixed (char* block = Block(environment))
                Check(CreateProcess(file, command, 0, 0, true, ExtendedStartupInfoPresent | UnicodeEnvironment | NoWindow | BelowNormalPriority, block, folder, &startup, &process));
            CloseHandle(process.Thread);
            return (process.Process, output);
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            CloseHandle(write);
            if (listed) DeleteProcThreadAttributeList(attributes);
            NativeMemory.Free((void*)attributes);
        }
    }

    private static void Read(SafeFileHandle output, Action<string> line)
    {
        using var stream = new FileStream(output, FileAccess.Read);
        using var text = new StreamReader(stream, Encoding.UTF8);
        while (text.ReadLine() is { } said) line(said);
    }

    public void Dispose()
    {
        DeleteAppContainerProfile(name);
        FreeSid(sid);
    }

    private static string Block(IReadOnlyDictionary<string, string> environment) =>
        string.Concat(environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => $"{pair.Key}={pair.Value}\0")) + "\0";

    private static void Check(bool worked)
    {
        if (!worked) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private const int AlreadyExists = unchecked((int)0x800700B7);
    private const uint WaitTimeout = 0x102, HandleFlagInherit = 1, KillOnJobClose = 0x2000, ExtendedStartupInfoPresent = 0x80000, UnicodeEnvironment = 0x400, NoWindow = 0x08000000, BelowNormalPriority = 0x4000;
    private const int ExtendedLimitInformation = 9, UseStdHandles = 0x100, AttributeCount = 3;
    private const nuint AttributeSecurityCapabilities = 0x20009, AttributeHandleList = 0x20002, AttributeJobList = 0x2000D;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public nint Descriptor; public int InheritHandle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities { public nint AppContainerSid, Capabilities; public uint Count, Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size; public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, Reserved2; public nint Reserved3, Input, Output, Error;
        public nint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateAppContainerProfile(string name, string displayName, string description, nint capabilities, uint count, out nint sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeleteAppContainerProfile(string name);

    [LibraryImport("advapi32.dll")]
    private static partial nint FreeSid(nint sid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out nint read, out nint write, SecurityAttributes* attributes, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(string file, char* line, nint processAttributes, nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, char* environment, string folder, StartupInfoEx* startup, ProcessInformation* process);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, JobObjectExtendedLimitInformation* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out uint code);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
