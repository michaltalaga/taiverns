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
/// purpose, and is not started again.
/// </summary>
/// <param name="run">Runs the peon once, until it ends or the token asks it to stop, and gives its exit code.</param>
/// <param name="wait">Waits between runs; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> unless a test gives its own.</param>
/// <param name="now">The time now; the system's clock unless a test gives its own.</param>
public sealed class Watchdog(Func<CancellationToken, Task<int>> run, Action<string> log, WatchdogTiming? timing = null, Func<TimeSpan, CancellationToken, Task>? wait = null, Func<DateTimeOffset>? now = null)
{
    private readonly WatchdogTiming timing = timing ?? WatchdogTiming.Default;
    private readonly Func<TimeSpan, CancellationToken, Task> wait = wait ?? Task.Delay;
    private readonly Func<DateTimeOffset> now = now ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Runs the peon until it stops on purpose, or until <paramref name="stop"/>; gives the last exit code.</summary>
    public async Task<int> RunAsync(CancellationToken stop)
    {
        var next = timing.FirstWait;
        while (true)
        {
            var started = now();
            var exitCode = await run(stop);
            if (exitCode == 0 || stop.IsCancellationRequested) return exitCode;
            if (now() - started >= timing.HealthyRun) next = timing.FirstWait;
            log($"The peon crashed (exit code {(exitCode < 0 ? $"0x{exitCode:X8}" : exitCode)}); starting it again in {next.TotalSeconds:0.#} s.");
            try { await wait(next, stop); }
            catch (OperationCanceledException) { return exitCode; }
            next = TimeSpan.FromTicks(Math.Min(next.Ticks * 2, timing.MaxWait.Ticks));
        }
    }

    /// <summary>
    /// Runs a peon as a child process. The child is told to stop by closing its standard input (it is started with
    /// <c>--watched</c>, which makes it stop when its input closes), so it also stops if the watchdog itself is killed; a
    /// child that hasn't stopped after <paramref name="grace"/> is killed. Given a <paramref name="status"/> sink, the
    /// watchdog opens a <see cref="StatusPipe"/>, names it to the child, and hands the sink what the child says on it.
    /// </summary>
    public static async Task<int> RunProcessAsync(string fileName, IEnumerable<string> arguments, TimeSpan grace, CancellationToken stop, IStatusSink? status = null)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardInput = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var pipe = status is null ? null : new StatusPipeListener();
        if (pipe is not null) foreach (var argument in new[] { StatusPipe.Option, pipe.Name }) start.ArgumentList.Add(argument);
        using var listening = new CancellationTokenSource();
        var reading = pipe?.ReadAsync(status!, listening.Token) ?? Task.CompletedTask;
        using var child = Process.Start(start) ?? throw new InvalidOperationException($"{fileName} didn't start.");
        try
        {
            await child.WaitForExitAsync(stop);
        }
        catch (OperationCanceledException)
        {
            child.StandardInput.Close();
            using var timeout = new CancellationTokenSource(grace);
            try { await child.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(CancellationToken.None); }
        }
        // What the child said before it ended is in the pipe already; a child that never connected leaves nothing to wait for.
        listening.CancelAfter(TimeSpan.FromSeconds(1));
        try { await reading; }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
        return child.ExitCode;
    }

    /// <summary>Stops <paramref name="stop"/> once standard input closes: how a watched peon learns that its watchdog wants it to stop, or is gone.</summary>
    public static void StopWhenInputCloses(CancellationTokenSource stop) => _ = Task.Run(async () =>
    {
        var input = Console.OpenStandardInput();
        var buffer = new byte[256];
        try { while (await input.ReadAsync(buffer) > 0) { } }
        catch (IOException) { }
        await stop.CancelAsync();
    });
}
