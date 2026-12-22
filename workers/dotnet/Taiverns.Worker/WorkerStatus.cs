// What a worker is doing, for its page (DESIGN.md, "The peon's page"): a snapshot of it now, the jobs it ended, and its
// log. The worker hands them to an IStatusSink: the page's board in its own process, or a pipe to the watchdog's.

using System.Text.Json;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker;

/// <summary>Where a worker's status goes, as it happens. Called from any thread.</summary>
public interface IStatusSink
{
    void Log(LogLine line);

    void Status(WorkerStatus status);

    void JobEnded(EndedJob job);

    /// <summary>The todos of the job in hand, once its inputs are here, for the page to show each one's input. Nothing by default.</summary>
    void Todos(JobTodos todos) { }

    /// <summary>A todo of the job in hand ended. Nothing by default.</summary>
    void TodoEnded(EndedTodo todo) { }

    /// <summary>A small picture of a todo's input image, or of its loot. Nothing by default.</summary>
    void Picture(TodoPicture picture) { }
}

public sealed record LogLine(DateTimeOffset At, string Text);

/// <summary>
/// The worker now: what it runs, its machine with the memory free now, its connections, its job, its cache, and its plugins'
/// engines as it loaded them. While it serves no pool, <c>PoolsNote</c> says why: its key has joined none, the server
/// refused the key, or it didn't answer (CONTEXT.md, decision 60). <c>FilesInUse</c>: the model files, by sha256, of its job
/// and of the model loaded, which a model fetched ahead never takes the place of.
/// </summary>
public sealed record WorkerStatus(string WorkerVersion, Uri Server, IReadOnlyList<PluginDeclaration> Plugins, Machine Machine, IReadOnlyList<PoolStatus> Pools, JobStatus? Job, LoadedModel? Loaded, CacheUse Cache, int CachedFiles, IReadOnlyList<EngineLoad>? Engines = null, string? PoolsNote = null, IReadOnlyList<string>? FilesInUse = null);

public enum ConnectionState { Connecting, Connected, Disconnected }

/// <summary>The worker's connection to one pool: since when it is in its state, the id the pool gave it, and why it last dropped.</summary>
public sealed record PoolStatus(string Pool, ConnectionState State, DateTimeOffset Since, string? WorkerId = null, string? Error = null);

/// <summary>What a job does, in the order it does it (DESIGN.md, "The peon", its loop).</summary>
public enum JobPhase { Downloading, Loading, Running, Uploading, Reporting }

/// <summary>The job in hand, and how far it is: its phase, the plugin's latest progress, and the file it downloads.</summary>
public sealed record JobStatus(string Pool, string Id, string Kind, int Attempt, string? Model, DateTimeOffset StartedAt, JobPhase Phase, DateTimeOffset PhaseStartedAt, Progress? Progress, DownloadStatus? Download);

/// <summary>A file on its way down: a model's file, by its role, or an input file (no role). Its size is null where unknown.</summary>
public sealed record DownloadStatus(string Sha256, string? Role, long Bytes, long? Size);

/// <summary>A model loaded, by its id ("name@version"), and the plugin that holds it.</summary>
public sealed record LoadedModel(string Id, string Plugin);

/// <summary>
/// How a job ended on this worker: done, failed, stopped (by the server, which said why), or lost when the worker
/// crashed on it, which only the watchdog sees.
/// </summary>
public enum JobOutcome { Done, Failed, Stopped, Lost }

public sealed record EndedJob(string Pool, string Id, string Kind, int Attempt, string? Model, DateTimeOffset StartedAt, DateTimeOffset EndedAt, JobOutcome Outcome, string? Reason = null, IReadOnlyDictionary<string, long>? Timings = null);

/// <summary>
/// A job's todos, as the page shows them: each one's input, cut short where it is long (<see cref="Page.TodosForPage"/>),
/// and its input files by sha256.
/// </summary>
public sealed record JobTodos(string Pool, string Id, int Attempt, string Kind, IReadOnlyList<TodoInput> Todos);

/// <summary>A todo's number, its input as the page shows it (null where it has none), and its input files by sha256.</summary>
public sealed record TodoInput(int Number, JsonElement? Input, IReadOnlyList<string> Files);

/// <summary>How one of a job's todos ended: with the seed it used, or its error.</summary>
public sealed record EndedTodo(string Pool, string Id, int Attempt, int Todo, long? Seed, string? Error);

/// <summary>
/// A small PNG of an image of a todo's: one of its input files, by its sha256, or of its loot (<c>File</c> null). Width and
/// height are the image's own, not the picture's.
/// </summary>
public sealed record TodoPicture(string Pool, string Id, int Attempt, int Todo, string? File, int Width, int Height, byte[] Png);
