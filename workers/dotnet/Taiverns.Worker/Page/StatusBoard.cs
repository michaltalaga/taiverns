using System.Security.Cryptography;
using System.Text.Json;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Setup;

namespace Taiverns.Worker.Page;

/// <summary>
/// What the peon's page shows (DESIGN.md, "The peon's page"): the peon as its watchdog sees it (its runs and crashes),
/// and what the peon itself said: its status, the jobs it ended, and its log. The watchdog holds it, so it outlives the
/// peon's crashes, and a job the peon was on when it crashed is recorded as lost. Without a watchdog, the peon holds its own.
/// It also holds how getting each plugin's engine goes, and passes on the page's requests to download one, and how the
/// fetches of models ahead of their quests go. And it holds the todos of the newest jobs, each one's input, how it ended,
/// and the pictures of its images, in memory alone: the page asks for them apart, since they change seldom and weigh more.
/// A person deletes an ended job from it, which its tAIvern keeps (CONTEXT.md, decision 71).
/// </summary>
public sealed class StatusBoard : IStatusSink, IEngineRequests
{
    /// <summary>How much it keeps: the newest log lines, jobs and crashes.</summary>
    public const int LogLines = 1000, Jobs = 50, Crashes = 50;

    /// <summary>How many jobs' todos it keeps, the newest, and how many bytes of their pictures in all: the oldest pictures go first.</summary>
    public const int TodoJobs = 10;
    public const long PictureBytes = 64L << 20;

    private readonly Lock gate = new();
    private readonly Func<DateTimeOffset> now;
    private readonly Queue<NumberedLine> log = new();
    private readonly List<EndedJob> jobs = [];
    private readonly List<Crash> crashes = [];
    private readonly List<EngineState> engines = [];
    private readonly List<FetchState> fetches = [];
    private readonly Dictionary<string, TaskCompletionSource<string>> requests = [];
    private readonly List<TodosEntry> todos = [];
    private readonly Dictionary<string, byte[]> pictures = new(StringComparer.Ordinal);
    private Queue<(TodosEntry Job, TodoEntry Todo, PictureView Picture)> pictureOrder = new();
    private long pictureBytes;
    private long todoChanges;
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

    /// <summary>A job's todos, newest first: one known already, as a new attempt of it, starts again.</summary>
    public void Todos(JobTodos job) => Change(() =>
    {
        var index = todos.FindIndex(entry => entry.Job.Id == job.Id && entry.Job.Attempt == job.Attempt);
        if (index >= 0) Forget(index);
        todos.Insert(0, new TodosEntry(job, job.Todos.Select(todo => new TodoEntry(todo)).ToList()) { Version = ++todoChanges });
        while (todos.Count > TodoJobs) Forget(todos.Count - 1);
    });

    public void TodoEnded(EndedTodo ended) => Change(() =>
    {
        if (Find(ended.Id, ended.Attempt, ended.Todo) is not { } found) return;
        var (job, todo) = found;
        (todo.Ended, todo.Seed, todo.Error) = (true, ended.Seed, ended.Error);
        job.Version = ++todoChanges;
    });

    /// <summary>A picture of a todo's, kept while its bytes and the newer pictures' fit in <see cref="PictureBytes"/>.</summary>
    public void Picture(TodoPicture picture) => Change(() =>
    {
        if (Find(picture.Id, picture.Attempt, picture.Todo) is not { } found || picture.Png.Length > PictureBytes) return;
        var (job, todo) = found;
        var view = new PictureView(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), picture.File, picture.Width, picture.Height);
        pictures[view.Id] = picture.Png;
        pictureBytes += picture.Png.Length;
        (picture.File is null ? todo.Loot : todo.Inputs).Add(view);
        pictureOrder.Enqueue((job, todo, view));
        job.Version = ++todoChanges;
        while (pictureBytes > PictureBytes && pictureOrder.TryDequeue(out var oldest))
        {
            if (!pictures.Remove(oldest.Picture.Id, out var bytes)) continue;
            pictureBytes -= bytes.Length;
            oldest.Todo.Inputs.Remove(oldest.Picture);
            oldest.Todo.Loot.Remove(oldest.Picture);
            oldest.Job.Version = ++todoChanges;
        }
    });

    /// <summary>
    /// Deletes an ended job from the page, as a person asks there: every attempt of it the board keeps, with their todos and
    /// pictures. Its tAIvern keeps it, and the crashes it was on stay. The job in hand stays, since the peon is on it.
    /// </summary>
    public JobDeletion DeleteJob(string id)
    {
        var deleted = JobDeletion.NotFound;
        Change(() =>
        {
            if (status?.Job?.Id == id)
            {
                deleted = JobDeletion.InHand;
                return;
            }
            if (jobs.RemoveAll(job => job.Id == id) > 0) deleted = JobDeletion.Deleted;
            for (var index = todos.Count - 1; index >= 0; index--)
            {
                if (todos[index].Job.Id != id) continue;
                Forget(index);
                deleted = JobDeletion.Deleted;
            }
        });
        return deleted;
    }

    /// <summary>The todos of a job it keeps, by its id and attempt; null for one it doesn't.</summary>
    public TodosView? TodosOf(string id, int attempt)
    {
        lock (gate)
        {
            if (todos.Find(entry => entry.Job.Id == id && entry.Job.Attempt == attempt) is not { } entry) return null;
            var job = entry.Job;
            return new TodosView(job.Pool, job.Id, job.Attempt, job.Kind, entry.Version, entry.Todos.Select(todo => new TodoView(todo.Input.Number, todo.Input.Input, todo.Input.Files, todo.Inputs.ToList(), todo.Loot.ToList(), todo.Ended, todo.Seed, todo.Error)).ToList());
        }
    }

    /// <summary>A picture's PNG, by its id; null once it is gone.</summary>
    public byte[]? PictureOf(string id)
    {
        lock (gate) return pictures.GetValueOrDefault(id);
    }

    private (TodosEntry Job, TodoEntry Todo)? Find(string id, int attempt, int number) =>
        todos.Find(entry => entry.Job.Id == id && entry.Job.Attempt == attempt) is { } job && job.Todos.Find(todo => todo.Input.Number == number) is { } todo ? (job, todo) : null;

    /// <summary>Lets go of a job's todos, and their pictures.</summary>
    private void Forget(int index)
    {
        var job = todos[index];
        foreach (var todo in job.Todos)
        {
            foreach (var picture in todo.Inputs.Concat(todo.Loot))
            {
                if (pictures.Remove(picture.Id, out var bytes)) pictureBytes -= bytes.Length;
            }
        }
        pictureOrder = new(pictureOrder.Where(kept => kept.Job != job));
        todos.RemoveAt(index);
    }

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
        lock (gate) return new(Watched, now(), StartedAt, runs, runningSince, restartAt, status, jobs.ToList(), crashes.ToList(), logged, engines.ToList(), fetches.ToList(), todos.Select(entry => new TodosMark(entry.Job.Id, entry.Job.Attempt, entry.Version)).ToList());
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

    /// <summary>A job's todos as kept, and the version of what is kept of them, which grows with each change.</summary>
    private sealed class TodosEntry(JobTodos job, List<TodoEntry> todos)
    {
        public JobTodos Job { get; } = job;
        public List<TodoEntry> Todos { get; } = todos;
        public long Version { get; set; }
    }

    /// <summary>A todo as kept: its input, its pictures, and how it ended.</summary>
    private sealed class TodoEntry(TodoInput input)
    {
        public TodoInput Input { get; } = input;
        public List<PictureView> Inputs { get; } = [];
        public List<PictureView> Loot { get; } = [];
        public bool Ended { get; set; }
        public long? Seed { get; set; }
        public string? Error { get; set; }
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
/// newest first, how many lines it has logged, how getting each plugin's engine goes, the fetches of models ahead, newest
/// first, and the jobs whose todos it keeps, newest first, each with the version of what it keeps of them, which the page
/// asks for when it changes.
/// </summary>
public sealed record BoardState(bool Watched, DateTimeOffset Now, DateTimeOffset StartedAt, int Runs, DateTimeOffset? RunningSince, DateTimeOffset? RestartAt, WorkerStatus? Worker, IReadOnlyList<EndedJob> Jobs, IReadOnlyList<Crash> Crashes, long Logged, IReadOnlyList<EngineState> Engines, IReadOnlyList<FetchState> Fetches, IReadOnlyList<TodosMark> Todos);

/// <summary>A job whose todos the board keeps, by its id and attempt, and the version of what it keeps of them.</summary>
public sealed record TodosMark(string Id, int Attempt, long Version);

/// <summary>A job's todos, as the page shows them, at a version.</summary>
public sealed record TodosView(string Pool, string Id, int Attempt, string Kind, long Version, IReadOnlyList<TodoView> Todos);

/// <summary>
/// A todo: its number, its input as the page shows it, its input files by sha256, the pictures of those that are images and
/// of its loot, whether it ended, and with what seed, or with what error.
/// </summary>
public sealed record TodoView(int Number, JsonElement? Input, IReadOnlyList<string> Files, IReadOnlyList<PictureView> Inputs, IReadOnlyList<PictureView> Loot, bool Ended, long? Seed, string? Error);

/// <summary>A picture the board keeps, by an id of its own: of an input file, by its sha256, or of loot (no file); and the image's own size.</summary>
public sealed record PictureView(string Id, string? File, int Width, int Height);

/// <summary>A model version fetched ahead of its quests, from the page: how many of its bytes are in the cache, and how it went.</summary>
public sealed record FetchState(string Pool, string Model, int Version, long Size, long Bytes, FetchPhase Phase, DateTimeOffset Since, string? Error = null);

public enum FetchPhase { Fetching, Done, Failed }

/// <summary>What became of a request to delete a job from the page: deleted, or refused since the board keeps none of it, or since the peon is on it.</summary>
public enum JobDeletion { Deleted, NotFound, InHand }

/// <summary>What became of a request to download an engine: taken, or refused since no plugin has that engine, or since that build isn't offered now.</summary>
public enum EngineRequest { Taken, NoSuchEngine, NotOffered }

/// <summary>A run of the peon that ended in a crash: when it started and ended, its exit code, and the job it was on.</summary>
public sealed record Crash(DateTimeOffset StartedAt, DateTimeOffset At, int ExitCode, string? JobId);

/// <summary>A log line, numbered from 1 in the order the board heard them.</summary>
public sealed record NumberedLine(long Number, DateTimeOffset At, string Text);
