namespace Taiverns.Worker.Tests;

public sealed class WatchdogTests
{
    private const int Crashed = unchecked((int)0xC0000005);
    private static readonly WatchdogTiming Timing = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8), TimeSpan.FromMinutes(5));

    [Fact]
    public async Task It_starts_a_crashed_peon_again_until_the_peon_stops_on_purpose()
    {
        var peon = new FakePeon(Crashed, Crashed, 0);

        var exitCode = await peon.Watchdog().RunAsync(CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(3, peon.Runs);
    }

    [Fact]
    public async Task It_waits_twice_as_long_after_each_crash_in_a_row_up_to_the_most()
    {
        var peon = new FakePeon(Crashed, Crashed, Crashed, Crashed, Crashed, Crashed, 0);

        await peon.Watchdog().RunAsync(CancellationToken.None);

        Assert.Equal(Timing.FirstWait, peon.Waits[0]);
        Assert.All(peon.Waits.Zip(peon.Waits.Skip(1)), pair => Assert.Equal(TimeSpan.FromTicks(Math.Min(pair.First.Ticks * 2, Timing.MaxWait.Ticks)), pair.Second));
        Assert.Equal(Timing.MaxWait, peon.Waits[^1]);
    }

    [Fact]
    public async Task A_crash_after_a_healthy_run_waits_only_the_first_wait()
    {
        var peon = new FakePeon(Crashed, Crashed, Crashed, 0) { RunFor = run => run == 3 ? Timing.HealthyRun : TimeSpan.Zero };

        await peon.Watchdog().RunAsync(CancellationToken.None);

        Assert.True(peon.Waits[1] > Timing.FirstWait);
        Assert.Equal(Timing.FirstWait, peon.Waits[2]);
    }

    [Fact]
    public async Task Stopping_the_watchdog_stops_the_peon_and_doesnt_start_it_again()
    {
        using var stop = new CancellationTokenSource();
        var runs = 0;
        var running = new TaskCompletionSource();
        var watchdog = new Watchdog(async (token, _) =>
        {
            runs++;
            running.SetResult();
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
            return Crashed;
        }, (_, _) => { }, Timing, (_, _) => Task.CompletedTask);

        var watching = watchdog.RunAsync(stop.Token);
        await running.Task;
        await stop.CancelAsync();

        Assert.Equal(Crashed, await watching);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_restart_asks_the_peon_to_end_and_starts_it_again_at_once()
    {
        var drained = new List<bool>();
        var waits = new List<TimeSpan>();
        Watchdog watchdog = null!;
        watchdog = new Watchdog(async (_, drain) =>
        {
            if (drained.Count == 0)
            {
                watchdog.Restart();
                await Task.Delay(Timeout.Infinite, drain).ContinueWith(_ => { }, TaskScheduler.Default);
            }
            drained.Add(drain.IsCancellationRequested);
            return 0;
        }, (_, _) => { }, Timing, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        var exitCode = await watchdog.RunAsync(CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal([true, false], drained);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task A_peon_that_crashes_as_it_ends_for_a_restart_starts_again_at_once()
    {
        var runs = 0;
        var waits = new List<TimeSpan>();
        Watchdog watchdog = null!;
        watchdog = new Watchdog((_, _) =>
        {
            runs++;
            if (runs > 1) return Task.FromResult(0);
            watchdog.Restart();
            return Task.FromResult(Crashed);
        }, (_, _) => { }, Timing, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        await watchdog.RunAsync(CancellationToken.None);

        Assert.Equal(2, runs);
        Assert.Empty(waits);
    }

    /// <summary>A peon that ends with the given exit codes in turn, on a clock of its own.</summary>
    private sealed class FakePeon(params int[] exitCodes)
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;

        public int Runs { get; private set; }
        public List<TimeSpan> Waits { get; } = [];
        public Func<int, TimeSpan> RunFor { get; init; } = _ => TimeSpan.Zero;

        public Watchdog Watchdog() => new((_, _) =>
        {
            Runs++;
            now += RunFor(Runs);
            return Task.FromResult(exitCodes[Runs - 1]);
        }, (_, _) => { }, Timing, (wait, _) =>
        {
            Waits.Add(wait);
            now += wait;
            return Task.CompletedTask;
        }, () => now);
    }
}
