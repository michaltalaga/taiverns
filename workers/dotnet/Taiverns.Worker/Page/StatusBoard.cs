using Taiverns.Worker.Engines;
using Taiverns.Worker.Setup;

namespace Taiverns.Worker.Page;

/// <summary>
/// What the peon's page shows (DESIGN.md, "The peon's page"): the peon as its watchdog sees it (its runs and crashes),
/// and what the peon itself said: its status, the jobs it ended, and its log. The watchdog holds it, so it outlives the
/// peon's crashes, and a job the peon was on when it crashed is recorded as lost. Without a watchdog, the peon holds its own.
/// It also holds how getting each plugin's engine goes, and passes on the page's requests to download one, and how the
/// fetches of models ahead of their quests go.
/// </summary>
public sealed class StatusBoard : IStatusSink, IEngineRequests
{
    /// <summary>How much it keeps: the newest log lines, jobs and crashes.</summary>
    public const int LogLines = 1000, Jobs = 50, Crashes = 50;

    private readonly Lock gate = new();
    private readonly Func<DateTimeOffset> now;
    private readonly Queue<NumberedLine> log = new();
    private readonly List<EndedJob> jobs = [];
    private readonly List<Crash> crashes = [];
    private readonly List<EngineState> engines = [];
    private readonly List<FetchState> fetches = [];
    private readonly Dictionary<string, TaskCompletionSource<string>> requests = [];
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

    /// <summary>How getting a plugin's engine goes now. A request to download it that nobody took is dropped once it downloads.</summary>
    public void Engine(EngineState state) => Change(() =>
    {
        var index = engines.FindIndex(engine => engine.Plugin == state.Plugin);
        if (index < 0) engines.Add(state);
        else engines[index] = state;
        if (state.Phase is not (EnginePhase.Waiting or EnginePhase.Failed)) requests.Remove(state.Plugin);
    });

    /// <summary>How fetching a model version ahead goes now, in place of how it went before.</summary>
    public void Fetch(FetchState state) => Change(() =>
    {
        var index = fetches.FindIndex(fetch => fetch.Pool == state.Pool && fetch.Model == state.Model && fetch.Version == state.Version);
        if (index >= 0) fetches.RemoveAt(index);
        Add(fetches, state, Jobs);
    });

    /// <summary>
    /// Asks for one of the builds offered for a plugin's engine to be downloaded, as the page does. It is taken only while the
    /// engine waits for a yes, or its download failed, and only for a build offered.
    /// </summary>
    public EngineRequest RequestEngine(string plugin, string build)
    {
        TaskCompletionSource<string> request;
        lock (gate)
        {
            if (engines.Find(engine => engine.Plugin == plugin) is not { } engine) return EngineRequest.NoSuchEngine;
            if (engine.Phase is not (EnginePhase.Waiting or EnginePhase.Failed) || !engine.Others.Prepend(engine.Build).Any(offer => offer?.Name == build)) return EngineRequest.NotOffered;
            request = Request(plugin);
        }
        request.TrySetResult(build);
        return EngineRequest.Taken;
    }

    /// <summary>Waits for the page to ask for one of the plugin's builds; a request made before it is called counts.</summary>
    public async Task<string> RequestedAsync(string plugin, CancellationToken cancellation)
    {
        TaskCompletionSource<string> request;
        lock (gate) request = Request(plugin);
        var build = await request.Task.WaitAsync(cancellation);
        lock (gate)
        {
            if (requests.GetValueOrDefault(plugin) == request) requests.Remove(plugin);
        }
        return build;
    }

    public BoardState Snapshot()
    {
        lock (gate) return new(Watched, now(), StartedAt, runs, runningSince, restartAt, status, jobs.ToList(), crashes.ToList(), logged, engines.ToList(), fetches.ToList());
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

    private TaskCompletionSource<string> Request(string plugin)
    {
        if (!requests.TryGetValue(plugin, out var request)) requests[plugin] = request = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return request;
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
/// newest first, how many lines it has logged, how getting each plugin's engine goes, and the fetches of models ahead, newest first.
/// </summary>
public sealed record BoardState(bool Watched, DateTimeOffset Now, DateTimeOffset StartedAt, int Runs, DateTimeOffset? RunningSince, DateTimeOffset? RestartAt, WorkerStatus? Worker, IReadOnlyList<EndedJob> Jobs, IReadOnlyList<Crash> Crashes, long Logged, IReadOnlyList<EngineState> Engines, IReadOnlyList<FetchState> Fetches);

/// <summary>A model version fetched ahead of its quests, from the page: how many of its bytes are in the cache, and how it went.</summary>
public sealed record FetchState(string Pool, string Model, int Version, long Size, long Bytes, FetchPhase Phase, DateTimeOffset Since, string? Error = null);

public enum FetchPhase { Fetching, Done, Failed }

/// <summary>What became of a request to download an engine: taken, or refused since no plugin has that engine, or since that build isn't offered now.</summary>
public enum EngineRequest { Taken, NoSuchEngine, NotOffered }

/// <summary>A run of the peon that ended in a crash: when it started and ended, its exit code, and the job it was on.</summary>
public sealed record Crash(DateTimeOffset StartedAt, DateTimeOffset At, int ExitCode, string? JobId);

/// <summary>A log line, numbered from 1 in the order the board heard them.</summary>
public sealed record NumberedLine(long Number, DateTimeOffset At, string Text);
