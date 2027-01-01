using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Taiverns.Worker.Sandboxes;

namespace Taiverns.Worker.Tests;

/// <summary>What a program in the peon's sandbox reaches of the machine: the folder it is given, and nothing else of the person's, nor the network.</summary>
public sealed class SandboxTests : IDisposable
{
    private const string Secret = "the person's own", Given = "given to the program", Kept = "what the program kept";

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns sandbox-");
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly List<string> said = [];

    public SandboxTests()
    {
        listener.Start();
        File.WriteAllText(Path.Combine(folder.FullName, "secret"), Secret);
        File.WriteAllText(Path.Combine(Shared.FullName, "given"), Given);
    }

    private DirectoryInfo Shared => folder.CreateSubdirectory("shared");

    private int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public void Dispose()
    {
        listener.Dispose();
        timeout.Dispose();
        folder.Delete(recursive: true);
    }

    private void Hear(string line)
    {
        lock (said) said.Add(line);
    }

    private void OnlyTheSharedFolderWasReached()
    {
        Assert.Contains(said, line => line.Contains(Given, StringComparison.Ordinal));
        Assert.DoesNotContain(said, line => line.Contains(Secret, StringComparison.Ordinal));
        Assert.Contains(Kept, File.ReadAllText(Path.Combine(Shared.FullName, "kept")));
        Assert.False(listener.Pending());
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task On_Windows_a_program_reaches_the_folder_it_is_given_and_neither_the_persons_files_nor_the_network()
    {
        using var sandbox = new AppContainer($"taiverns-test-{Guid.NewGuid():N}");
        sandbox.Allow(Shared, FileSystemRights.Modify);
        var system = Environment.SystemDirectory;
        var environment = new Dictionary<string, string> { ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows), ["PATH"] = system, ["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
        Task<int> RunAsync(string program, params string[] arguments) => sandbox.RunAsync(Path.Combine(system, program), arguments, Shared.FullName, environment, Hear, timeout.Token);

        File.WriteAllLines(Path.Combine(Shared.FullName, "try.cmd"), ["@type given", $"@echo {Kept}>kept", "@type ..\\secret"]);
        var refused = await RunAsync("cmd.exe", "/d", "/c", "try.cmd");
        var unconnected = await RunAsync("curl.exe", "--max-time", "5", $"http://127.0.0.1:{Port}/");

        OnlyTheSharedFolderWasReached();
        Assert.NotEqual(0, refused);
        Assert.NotEqual(0, unconnected);
    }

    /// <summary>It runs where the machine has the bloodshot plugin's engine, whose small system is the one the sandbox was made for.</summary>
    [LinuxSystemFact]
    public async Task On_Linux_a_program_reaches_the_folder_it_is_given_and_neither_the_persons_files_nor_the_network()
    {
        var sandbox = new Bubblewrap(LinuxSystemFactAttribute.System());
        var tries = $"cat given; echo '{Kept}' > kept; cat '{folder.FullName}/secret' /proc/*/environ; (echo > /dev/tcp/127.0.0.1/{Port}) && echo connected; touch /etc/mine && echo written; exit 3";

        var exitCode = await sandbox.RunAsync("/bin/bash", ["-c", tries], "/tmp/shared", [new(Shared, "/tmp/shared")], new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" }, Hear, timeout.Token);

        Assert.Equal(3, exitCode);
        OnlyTheSharedFolderWasReached();
        Assert.DoesNotContain(said, line => line is "connected" or "written" || line.Contains("DOTNET", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("", "\"\"")]
    [InlineData("""say "it" """, "\"say \\\"it\\\" \"")]
    [InlineData("""C:\a folder\""", "\"C:\\a folder\\\\\"")]
    [InlineData("""C:\folder\""", "C:\\folder\\")]
    public void An_argument_reaches_a_Windows_program_as_it_was_given(string argument, string written) => Assert.Equal($"first {written}", WindowsCommandLine.Of(["first", argument]));
}

/// <summary>A test of what only Windows has.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "It tests Windows' own sandbox.";
    }
}

/// <summary>A test that runs programs in the small system of the bloodshot plugin's engine for Linux, in the folder <c>TAIVERNS_BLOODSHOT_ENGINE</c> names.</summary>
public sealed class LinuxSystemFactAttribute : FactAttribute
{
    private const string Engine = "TAIVERNS_BLOODSHOT_ENGINE";

    public LinuxSystemFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine))) Skip = $"It runs on Linux, in a system of its own: set {Engine} to the folder with the bloodshot plugin's engine.";
    }

    public static DirectoryInfo System() => new(Environment.GetEnvironmentVariable(Engine)!);
}
