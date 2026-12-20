namespace Taiverns.Worker.Tests;

/// <summary>A test of what happens on Linux and macOS alone, skipped on Windows.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Runs on Linux and macOS: Windows ties a program to the peon by a job object.";
    }
}

public sealed class ChildProcessesTests
{
    /// <summary>A program, as this system's shell runs one: it prints two lines and a variable it was given, and ends with 3.</summary>
    private static (string File, string[] Arguments) Program() => OperatingSystem.IsWindows()
        ? ("cmd.exe", ["/c", "echo first& echo %MY_VALUE%& exit 3"])
        : ("/bin/sh", ["-c", "echo first; echo \"$MY_VALUE\"; exit 3"]);

    [Fact]
    public void A_program_beside_the_peon_gets_its_variables_and_hands_on_its_lines_and_its_exit_code()
    {
        var lines = new List<string>();
        var (file, arguments) = Program();

        using var process = ChildProcesses.Start(file, arguments, Path.GetTempPath(), new Dictionary<string, string> { ["MY_VALUE"] = "my value" }, line => { lock (lines) lines.Add(line.Trim()); });

        Assert.True(process.WaitForExit(30_000), "the program still runs");
        process.WaitForExit();
        Assert.Equal(3, process.ExitCode);
        lock (lines) Assert.Equal(["first", "my value"], lines);
    }

    [Fact]
    public void A_programs_lines_are_read_as_UTF_8()
    {
        const string Block = "\u2588";
        var lines = new List<string>();
        var (file, arguments) = OperatingSystem.IsWindows()
            ? ("powershell.exe", new[] { "-NoProfile", "-Command", "[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false; [Console]::WriteLine([string][char]0x2588)" })
            : ("/bin/sh", ["-c", "printf '\\342\\226\\210\\n'"]);

        using var process = ChildProcesses.Start(file, arguments, Path.GetTempPath(), new Dictionary<string, string>(), line => { lock (lines) lines.Add(line.Trim()); });

        Assert.True(process.WaitForExit(30_000), "the program still runs");
        process.WaitForExit();
        lock (lines) Assert.Equal([Block], lines);
    }

    [UnixFact]
    public void A_program_beside_the_peon_ends_when_the_peon_s_end_of_its_input_closes_as_it_does_when_the_peon_ends()
    {
        using var process = ChildProcesses.Start("sleep", ["300"], Path.GetTempPath(), new Dictionary<string, string>(), _ => { });

        Assert.False(process.WaitForExit(500), "the program ended by itself");
        process.StandardInput.Close();

        Assert.True(process.WaitForExit(10_000), "the program still runs");
        Assert.NotEqual(0, process.ExitCode);
    }

    [Fact]
    public void Stopping_a_program_beside_the_peon_ends_it()
    {
        var (file, arguments) = OperatingSystem.IsWindows() ? ("ping.exe", new[] { "-n", "300", "127.0.0.1" }) : ("sleep", ["300"]);
        using var process = ChildProcesses.Start(file, arguments, Path.GetTempPath(), new Dictionary<string, string>(), _ => { });

        ChildProcesses.Stop(process);

        Assert.True(process.HasExited);
    }

    [Theory]
    [InlineData(128 + 9)]
    [InlineData(128 + 11)]
    public void A_program_a_signal_ended_is_said_to_be_so_off_Windows(int code)
    {
        var said = ChildProcesses.ExitCode(code, windows: false);

        Assert.StartsWith(code.ToString(System.Globalization.CultureInfo.InvariantCulture), said, StringComparison.Ordinal);
        Assert.Contains((code - 128).ToString(System.Globalization.CultureInfo.InvariantCulture), said[3..], StringComparison.Ordinal);
        Assert.NotEqual(said, ChildProcesses.ExitCode(code, windows: true));
    }
}
