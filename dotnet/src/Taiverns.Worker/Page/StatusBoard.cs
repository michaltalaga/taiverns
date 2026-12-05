namespace Taiverns.Worker.Page;

/// <summary>
/// What the peon's page shows (DESIGN.md, "The peon's page"): the peon as its watchdog sees it (its runs and crashes),
/// and what the peon itself said: its status, the jobs it ended, and its log. The watchdog holds it, so it outlives the
/// peon's crashes, and a job the peon was on when it crashed is recorded as lost. Without a watchdog, the peon holds its own.
/// </summary>
public sealed class StatusBoard : IStatusSink
{
    /// <summary>How much it keeps: the newest log lines, jobs and crashes.</summary>
    public const int LogLines = 1000, Jobs = 50, Crashes = 50;

    private readonly Lock gate = new();
    private readonly Func<DateTimeOffset> now;
    private readonly Queue<NumberedLine> log = new();
    private readonly List<EndedJob> jobs = [];
    private readonly List<Crash> crashes = [];
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long version;
    private long logged;
    private int runs;
    private DateTimeOffset? runningSince;
    private DateTimeOffset? restartAt;
    private WorkerStatus? status;

    /// <param name="watched">Whether a watchdog runs the peon, and starts it again after a crash.</param>
    /// <param name="now">The time now; the system's clock unless a test gives its own.</param>
    public StatusBoard(bool watched, Func<DateTimeOffset>? now = null)
    {
        Watched = watched;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        StartedAt = this.now();
    }

    public bool Watched { get; }

    public DateTimeOffset StartedAt { get; }

    /// <summary>Grows with each change.</summary>
    public long Version
    {
        get { lock (gate) return version; }
    }

    /// <summary>A run of the peon starts. The last run's status stays until the new run sends its own.</summary>
    public void PeonStarted() => Change(() =>
    {
        runs++;
        runningSince = now();
        restartAt = null;
    });

    /// <summary>
    /// The peon's run ended, on purpose (exit code 0) or in a crash. The job it was on, if any, is lost. Its last status
    /// stays, for its machine and plugins, but with no job, no model loaded and no connection, since its process is gone.
    /// </summary>
    public void PeonExited(int exitCode) => Change(() =>
    {
        var at = now();
        var job = status?.Job;
        if (job is not null) Add(jobs, new EndedJob(job.Pool, job.Id, job.Kind, job.Attempt, job.Model, job.StartedAt, at, JobOutcome.Lost), Jobs);
        if (exitCode != 0) Add(crashes, new Crash(runningSince ?? at, at, exitCode, job?.Id), Crashes);
        runningSince = null;
        status = status is null ? null : status with { Job = null, Loaded = null, Pools = status.Pools.Select(pool => pool with { State = ConnectionState.Disconnected, Since = at, WorkerId = null }).ToList() };
    });

    /// <summary>The watchdog waits before it starts the peon again.</summary>
    public void Restarting(TimeSpan wait) => Change(() => restartAt = now() + wait);

    public void Log(LogLine line) => Change(() =>
    {
        log.Enqueue(new NumberedLine(++logged, line.At, line.Text));
        while (log.Count > LogLines) log.Dequeue();
    });

    /// <summary>The peon's status. One that comes while no run is going, from a run that already ended, is dropped.</summary>
    public void Status(WorkerStatus status) => Change(() =>
    {
        if (runningSince is not null) this.status = status;
    });

    public void JobEnded(EndedJob job) => Change(() =>
    {
        Add(jobs, job, Jobs);
        if (status?.Job is { } running && running.Id == job.Id && running.Attempt == job.Attempt) status = status with { Job = null };
    });

    public BoardState Snapshot()
    {
        lock (gate) return new(Watched, now(), StartedAt, runs, runningSince, restartAt, status, jobs.ToList(), crashes.ToList(), logged);
    }

    /// <summary>The log lines kept after line <paramref name="number"/>, oldest first.</summary>
    public IReadOnlyList<NumberedLine> LogAfter(long number)
    {
        lock (gate) return log.Where(line => line.Number > number).ToList();
    }

    /// <summary>Waits until the board's <see cref="Version"/> is no longer <paramref name="seen"/>, and returns it.</summary>
    public async Task<long> WaitForChangeAsync(long seen, CancellationToken cancellation)
    {
        Task changing;
        lock (gate)
        {
            if (version != seen) return version;
            changing = changed.Task;
        }
        await changing.WaitAsync(cancellation);
        return Version;
    }

    private void Change(Action change)
    {
        TaskCompletionSource done;
        lock (gate)
        {
            change();
            version++;
            done = changed;
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        done.TrySetResult();
    }

    /// <summary>Adds an item first, and keeps the newest <paramref name="most"/>.</summary>
    private static void Add<T>(List<T> list, T item, int most)
    {
        list.Insert(0, item);
        if (list.Count > most) list.RemoveRange(most, list.Count - most);
    }
}

/// <summary>
/// The board at a glance, as the page shows it: the peon's runs, when the watchdog starts it again after a crash, its
/// latest status (null until it first says; from its last run while it isn't running), the jobs it ended and its crashes,
/// newest first, and how many lines it has logged.
/// </summary>
public sealed record BoardState(bool Watched, DateTimeOffset Now, DateTimeOffset StartedAt, int Runs, DateTimeOffset? RunningSince, DateTimeOffset? RestartAt, WorkerStatus? Worker, IReadOnlyList<EndedJob> Jobs, IReadOnlyList<Crash> Crashes, long Logged);

/// <summary>A run of the peon that ended in a crash: when it started and ended, its exit code, and the job it was on.</summary>
public sealed record Crash(DateTimeOffset StartedAt, DateTimeOffset At, int ExitCode, string? JobId);

/// <summary>A log line, numbered from 1 in the order the board heard them.</summary>
public sealed record NumberedLine(long Number, DateTimeOffset At, string Text);
