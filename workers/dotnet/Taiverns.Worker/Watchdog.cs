using System.Diagnostics;
using Taiverns.Worker.Page;

namespace Taiverns.Worker;

/// <summary>How long the watchdog waits before starting a crashed peon again: <see cref="FirstWait"/>, doubled after each crash in a row up to <see cref="MaxWait"/>, and back to the first once a run lasted <see cref="HealthyRun"/>.</summary>
public sealed record WatchdogTiming(TimeSpan FirstWait, TimeSpan MaxWait, TimeSpan HealthyRun)
{
    public static WatchdogTiming Default { get; } = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
}

/// <summary>
/// Runs the peon again whenever it crashes (CONTEXT.md, decision 7). A plugin's native crash ends the peon's whole process;
/// the job's lease brings the job back, and the server fails a job lost twice. A peon that ends with exit code 0 stopped on
/// purpose, and is not started again, unless the watchdog asked it to end so as to start it again (<see cref="Restart"/>):
/// then it starts again at once, whatever its exit code, and no crash is counted.
/// </summary>
/// <param name="run">
/// Runs the peon once, until it ends or the first token asks it to stop, and gives its exit code. The second token asks the
/// peon to end once its job is done (<see cref="Restart"/>).
/// </param>
/// <param name="wait">Waits between runs; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> unless a test gives its own.</param>
/// <param name="now">The time now; the system's clock unless a test gives its own.</param>
public sealed class Watchdog(Func<CancellationToken, CancellationToken, Task<int>> run, Logger log, WatchdogTiming? timing = null, Func<TimeSpan, CancellationToken, Task>? wait = null, Func<DateTimeOffset>? now = null)
{
    /// <summary>The line a watched peon reads on its input as a request to end once its job is done.</summary>
    public const string DrainLine = "drain";

    private readonly WatchdogTiming timing = timing ?? WatchdogTiming.Default;
    private readonly Func<TimeSpan, CancellationToken, Task> wait = wait ?? Task.Delay;
    private readonly Func<DateTimeOffset> now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock gate = new();
    private CancellationTokenSource restart = new();

    /// <summary>
    /// Asks the peon to end once its job is done, and starts it again at once: how a change of the plugins turned on reaches
    /// it (CONTEXT.md, decision 48). Asked between runs, the next run ends as soon as it starts.
    /// </summary>
    public void Restart()
    {
        lock (gate) restart.Cancel();
    }

    /// <summary>Runs the peon until it stops on purpose, or until <paramref name="stop"/>; gives the last exit code.</summary>
    public async Task<int> RunAsync(CancellationToken stop)
    {
        var next = timing.FirstWait;
        while (true)
        {
            CancellationTokenSource asked;
            lock (gate) asked = restart;
            var started = now();
            var exitCode = await run(stop, asked.Token);
            if (stop.IsCancellationRequested) return exitCode;
            if (asked.IsCancellationRequested)
            {
                lock (gate) restart = new CancellationTokenSource();
                asked.Dispose();
                if (exitCode == 0) log("Starting the peon again.");
                else log($"The peon crashed as it ended (exit code {Code(exitCode)}); starting it again.", Tone.Error);
                next = timing.FirstWait;
                continue;
            }
            if (exitCode == 0) return exitCode;
            if (now() - started >= timing.HealthyRun) next = timing.FirstWait;
            log($"The peon crashed (exit code {Code(exitCode)}); starting it again in {next.TotalSeconds:0.#} s.", Tone.Error);
            try { await wait(next, stop); }
            catch (OperationCanceledException) { return exitCode; }
            next = TimeSpan.FromTicks(Math.Min(next.Ticks * 2, timing.MaxWait.Ticks));
        }
    }

    private static string Code(int exitCode) => exitCode < 0 ? $"0x{exitCode:X8}" : exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Runs a peon as a child process. The child is told to stop by closing its standard input (it is started with
    /// <c>--watched</c>, which makes it stop when its input closes), so it also stops if the watchdog itself is killed; a
    /// child that hasn't stopped after <paramref name="grace"/> is killed. <paramref name="drain"/> writes <see cref="DrainLine"/>
    /// to its input, which asks it to end once its job is done. Given a <paramref name="status"/> sink, the watchdog opens a
    /// <see cref="StatusPipe"/>, names it to the child, and hands the sink what the child says on it; what the child asks there
    /// for the page open on the dashboard, <paramref name="page"/> answers. Given an
    /// <paramref name="output"/>, the child's output and errors go to it line by line, rather than to the console the two
    /// share, so that the watchdog can write them around a progress it draws in place. <paramref name="environment"/> adds to the
    /// child's environment.
    /// </summary>
    public static async Task<int> RunProcessAsync(string fileName, IEnumerable<string> arguments, TimeSpan grace, CancellationToken stop, IStatusSink? status = null, CancellationToken drain = default, Action<string>? output = null, IReadOnlyDictionary<string, string>? environment = null, IPageAnswers? page = null)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardInput = true, RedirectStandardOutput = output is not null, RedirectStandardError = output is not null, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        using var pipe = status is null ? null : new StatusPipeListener();
        if (pipe is not null) foreach (var argument in new[] { StatusPipe.Option, pipe.Name }) start.ArgumentList.Add(argument);
        using var listening = new CancellationTokenSource();
        var reading = pipe?.ReadAsync(status!, listening.Token, page) ?? Task.CompletedTask;
        using var child = Process.Start(start) ?? throw new InvalidOperationException($"{fileName} didn't start.");
        var relaying = output is null ? Task.CompletedTask : Task.WhenAll(RelayAsync(child.StandardOutput, output), RelayAsync(child.StandardError, output));
        var input = new object();
        using var draining = drain.Register(() =>
        {
            lock (input)
            {
                try
                {
                    child.StandardInput.WriteLine(DrainLine);
                    child.StandardInput.Flush();
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
            }
        });
        try
        {
            await child.WaitForExitAsync(stop);
        }
        catch (OperationCanceledException)
        {
            lock (input) child.StandardInput.Close();
            using var timeout = new CancellationTokenSource(grace);
            try { await child.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(CancellationToken.None); }
        }
        // What the child said before it ended is in the pipe already; a child that never connected leaves nothing to wait for.
        listening.CancelAfter(TimeSpan.FromSeconds(1));
        try { await reading; }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
        // So is what it wrote, unless a program it started holds its output open still.
        await Task.WhenAny(relaying, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
        return child.ExitCode;
    }

    /// <summary>
    /// Hands on what a child writes, a line at a time: a line ends at a line feed, without the carriage return before it, and
    /// what is left when the output ends is a line too.
    /// </summary>
    internal static async Task RelayAsync(TextReader reader, Action<string> line)
    {
        var buffer = new char[4096];
        var pending = new System.Text.StringBuilder();
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
            {
                var from = 0;
                for (var at = 0; at < read; at++)
                {
                    if (buffer[at] != '\n') continue;
                    pending.Append(buffer, from, at - from);
                    if (pending.Length > 0 && pending[^1] == '\r') pending.Length--;
                    line(pending.ToString());
                    pending.Clear();
                    from = at + 1;
                }
                pending.Append(buffer, from, read - from);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
        if (pending.Length > 0) line(pending.ToString());
    }

    /// <summary>
    /// Hears the watchdog on standard input, as a watched peon: <see cref="DrainLine"/> requests <paramref name="drain"/>, and
    /// the input closing, when the watchdog wants the peon to stop or is gone, requests <paramref name="stop"/>.
    /// </summary>
    public static void HearWatchdog(CancellationTokenSource stop, CancellationTokenSource drain) => _ = Task.Run(async () =>
    {
        using var input = new StreamReader(Console.OpenStandardInput());
        try
        {
            while (await input.ReadLineAsync() is { } line)
                if (line.Trim() == DrainLine) await drain.CancelAsync();
        }
        catch (IOException) { }
        await stop.CancelAsync();
    });
}
