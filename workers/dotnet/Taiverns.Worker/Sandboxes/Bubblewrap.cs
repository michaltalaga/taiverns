namespace Taiverns.Worker.Sandboxes;

/// <summary>A folder of this machine's as a sandboxed program sees it, at another path, to read and write; with none, an empty one is there, which goes when the program ends.</summary>
internal sealed record SharedFolder(DirectoryInfo? Folder, string At);

/// <summary>
/// The sandbox of Linux, bubblewrap, for programs the peon didn't make (CONTEXT.md, decision 88): what runs in it sees a whole small
/// system unpacked in a folder (<paramref name="system"/>) in place of this machine's, which it can only read, no network, no other
/// program, and the folders it is given; with its graphics, and a temp folder that goes when it ends. Whatever it started ends with it.
/// </summary>
internal sealed class Bubblewrap(DirectoryInfo system)
{
    private const string Libraries = "usr/lib/x86_64-linux-gnu", DriverFolder = "/run/graphics";

    /// <summary>The machine's own bubblewrap, which some systems (Ubuntu since 25.04) let make a sandbox where no other program may.</summary>
    private const string Installed = "/usr/bin/bwrap";

    /// <summary>How far the programs give way to the machine's others, of 19 (<see cref="ChildProcesses.GiveWay"/>).</summary>
    private const string Niceness = "5";

    /// <summary>What the graphics drivers read of the machine: which cards there are, and where.</summary>
    private static readonly string[] Hardware = ["/sys/bus", "/sys/class", "/sys/dev", "/sys/devices"];

    private static readonly string[] DriverFolders = ["/usr/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib/x86_64-linux-gnu/nvidia/current", "/usr/lib"];

    /// <summary>NVIDIA's driver's own libraries, which must be those of the machine's driver: the other drivers' come in the system's folder.</summary>
    private static readonly string[] DriverLibraries = ["libnvidia-*.so*", "libGLX_nvidia.so*", "libEGL_nvidia.so*", "libcuda.so*", "libnvcuvid.so*"];

    private const string NvidiaDriverAt = $"{DriverFolder}/nvidia_icd.json";

    private static readonly string[] DriverDescriptions = ["/usr/share/vulkan/icd.d/nvidia_icd.json", "/etc/vulkan/icd.d/nvidia_icd.json", "/usr/share/vulkan/icd.d/nvidia_icd.x86_64.json"];

    /// <summary>The file that tells Vulkan of NVIDIA's driver, as a program in the sandbox sees it; null on a machine without the driver.</summary>
    public static string? NvidiaDriver => Description is null ? null : NvidiaDriverAt;

    private static string? Description => DriverDescriptions.FirstOrDefault(File.Exists);

    /// <summary>
    /// Runs a program in the sandbox, in the folder <paramref name="at"/> of its system, with <paramref name="environment"/> alone, nothing
    /// of the peon's own, and gives its exit code. Its output and errors go, line by line, to <paramref name="line"/>.
    /// </summary>
    public async Task<int> RunAsync(string file, IReadOnlyList<string> arguments, string at, IReadOnlyList<SharedFolder> folders, IReadOnlyDictionary<string, string> environment, Action<string> line, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // Started by env with nothing in its environment: a program can read that of the sandbox's first process, which is bubblewrap's own.
        List<string> command = ["-i", "nice", "-n", Niceness, .. Program(), .. Options(folders, environment), "--chdir", at, "--", file, .. arguments];
        using var process = ChildProcesses.Start("/usr/bin/env", command, system.FullName, new Dictionary<string, string>(), line);
        try { await process.WaitForExitAsync(cancellation); }
        catch (OperationCanceledException)
        {
            ChildProcesses.Stop(process);
            throw;
        }
        return process.ExitCode;
    }

    /// <summary>Bubblewrap itself: the machine's own where it has one, else the one in the system's folder, run with the libraries there.</summary>
    private IEnumerable<string> Program() => File.Exists(Installed)
        ? [Installed]
        : [Path.Combine(system.FullName, Libraries, "ld-linux-x86-64.so.2"), "--library-path", Path.Combine(system.FullName, Libraries), Path.Combine(system.FullName, "usr/bin/bwrap")];

    private IEnumerable<string> Options(IReadOnlyList<SharedFolder> folders, IReadOnlyDictionary<string, string> environment) =>
    [
        "--unshare-all", "--die-with-parent", "--new-session", "--cap-drop", "ALL",
        "--ro-bind", system.FullName, "/", "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp", "--tmpfs", "/run",
        .. Graphics(),
        .. folders.SelectMany(shared => shared.Folder is { } folder ? (string[])["--bind", folder.FullName, shared.At] : ["--tmpfs", shared.At]),
        .. environment.SelectMany(pair => (string[])["--setenv", pair.Key, pair.Value]),
    ];

    /// <summary>The machine's graphics: its cards' devices, what the drivers read of them, and NVIDIA's driver.</summary>
    private static IEnumerable<string> Graphics()
    {
        foreach (var option in (string[])["--tmpfs", "/sys", .. Hardware.SelectMany(folder => (string[])["--ro-bind-try", folder, folder]), "--remount-ro", "/sys"]) yield return option;
        foreach (var device in Devices()) foreach (var option in (string[])["--dev-bind-try", device, device]) yield return option;
        if (Description is not { } description) yield break;
        foreach (var library in DriverLibraries.SelectMany(LibrariesNamed).DistinctBy(Path.GetFileName))
            foreach (var option in (string[])["--ro-bind-try", library, $"{DriverFolder}/{Path.GetFileName(library)}"]) yield return option;
        foreach (var option in (string[])["--ro-bind", description, NvidiaDriverAt, "--setenv", "LD_LIBRARY_PATH", DriverFolder, "--setenv", "VK_ADD_DRIVER_FILES", NvidiaDriverAt]) yield return option;
    }

    private static IEnumerable<string> Devices() => Directory.EnumerateFileSystemEntries("/dev", "nvidia*").Prepend("/dev/dri");

    private static IEnumerable<string> LibrariesNamed(string pattern) => DriverFolders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, pattern));
}
