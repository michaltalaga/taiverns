// The wire types of tAIverns' API that a quest giver (and the worker) reads and writes. They follow the server's own types
// in server/shared, which are the reference for the protocol (CONTEXT.md, decision 20); the contract tests hold them to it.
// Plain words throughout: a tAIvern is a pool, a quest is a job, a peon is a worker, a user is an account.
// Enums go on the wire in camelCase (Wire.Json).

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Taiverns.Client;

public enum JobState { Queued, Leased, Running, Succeeded, Failed, Cancelled }

public enum PriorityClass { Interactive, Batch }

public enum AttemptOutcome { Succeeded, Failed, Lost, TimedOut, Cancelled }

/// <summary>Why a queued job waits; <see cref="Other"/> for a reason this client doesn't know, from a newer server.</summary>
public enum WaitingReason { NoWorkers, NoPlugin, Requirements, Busy, ClientAway, Other }

/// <summary>Interactive jobs go before batch ones; within a class, a higher value goes first.</summary>
public sealed record Priority(PriorityClass Class, int Value)
{
    public static Priority Batch { get; } = new(PriorityClass.Batch, 0);
    public static Priority Interactive { get; } = new(PriorityClass.Interactive, 0);
}

/// <summary>What a worker's machine must have, matched against its totals. Null fields ask nothing.</summary>
public sealed record Requirements([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Gpu = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? VramGb = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RamGb = null);

/// <summary>
/// Progress, as a worker reports it. The preview is a file, by sha256 (CONTEXT.md, decision 13). <c>Todo</c>: which of the
/// job's todos the worker is on, from 1, out of <c>Todos</c>; null from a worker that doesn't say.
/// </summary>
public sealed record Progress(string? Stage = null, int? Step = null, int? Steps = null, string? Message = null, string? Preview = null, int? Todo = null, int? Todos = null)
{
    public override string ToString() => string.Join(" ", new[] { Todos > 1 ? $"todo {Todo}/{Todos}" : null, Stage, Step is null ? null : Steps is null ? $"{Step}" : $"{Step}/{Steps}", Message }.Where(part => part is not null));
}

/// <summary>A JSON document that travels as a file, by its sha256 and its size in bytes: a todo's input, or its output (CONTEXT.md, decision 55).</summary>
public sealed record JsonFile(string Sha256, long Size);

/// <summary>One of a job's todos, as the server holds it: its input, a JSON document, if it has one, and its input files, by sha256.</summary>
public sealed record Todo(JsonFile? Input, IReadOnlyList<string> Files);

/// <summary>
/// One todo's loot, as the server holds it: its output document (<see cref="OutputDocument"/>) and its output files, by
/// sha256; or, for a todo that failed, its error, with no output and no files. <see cref="PostedJob.ResultsAsync"/> reads it.
/// </summary>
public sealed record TodoResult(JsonFile? Output, IReadOnlyList<string> Files, JobError? Error);

/// <summary>A job's result, its loot: one for each of its todos, in their order.</summary>
public sealed record JobResult(IReadOnlyList<TodoResult> Todos);

/// <summary>What a todo's output document holds: the kind's own output, with the seed and the settings the plugin ran it with, which a replay needs.</summary>
public sealed record OutputDocument(JsonNode? Output, long? Seed, JsonNode? Parameters);

/// <summary>
/// A todo's result, as the client reads it: the kind's own output, with the seed and the settings the plugin ran it with,
/// and its output files, by sha256; or, for a todo that failed, its error. The server keeps only the hash of its output
/// document, which the client reads from its loot folder or the pool's store.
/// </summary>
public sealed record TodoOutput(JsonNode? Output, long? Seed, JsonNode? Parameters, IReadOnlyList<string> Files, JobError? Error)
{
    /// <summary>The output, read as the kind's own type.</summary>
    public T? OutputAs<T>() => Output is null ? default : Output.Deserialize<T>(Wire.Json);
}

/// <summary>
/// What the server takes in a job, at most (DESIGN.md, "Limits"): todos, input files listed across them (a file listed by
/// two todos counts twice), output files across a result, and the bytes of one todo's input or output document.
/// </summary>
public static class JobLimits
{
    public const int MaxTodos = 256;
    public const int MaxJobFiles = 1024;
    public const int MaxResultFiles = 4096;
    public const int MaxJsonBytes = 4 * 1024 * 1024;
    /// <summary>The most tags a job may carry (<see cref="JobOptions.Tags"/>), and a listing may ask for.</summary>
    public const int MaxTags = 16;
    /// <summary>The longest a job's tag may be, in characters.</summary>
    public const int MaxTagLength = 100;
}

/// <summary>
/// Why a job or an attempt failed, or why the server cancelled a job. The code is a plugin's own, or the server's: "lost",
/// "lostTwice", "timedOut"; and "clientAway" for a job the server cancelled because its client went with the only copy of
/// its input files and didn't come back in time (<see cref="JobOptions.ClientAwaySeconds"/>). A code this client doesn't
/// know is read as it is.
/// </summary>
public sealed record JobError(string? Code, string Message, bool Retryable);

/// <summary>
/// What a worker records of a run, so that it can be replayed and checked (DESIGN.md, principle 5): the plugin and its
/// exact version among it. Each todo's seed and settings are in its output document, with its loot (<see cref="OutputDocument"/>).
/// </summary>
public sealed record RunRecord(string Plugin, string? PluginVersion, string WorkerVersion, RecordedModel? Model, IReadOnlyDictionary<string, long> Timings, TransferRecord? Transfer = null);

/// <summary>How a file went between a job's client and its worker: directly within one network, directly across the internet, or through the pool's store.</summary>
public enum TransferPath { Local, Internet, Store }

/// <summary>How an attempt's files moved, its todos' documents among them: its input files, to the worker, and its output files, back. Null where none moved: there were none, or all were in the worker's cache.</summary>
public sealed record TransferRecord(TransferPath? Inputs, TransferPath? Outputs);

/// <summary>The model a run used, as "name@version", with its files' hashes.</summary>
public sealed record RecordedModel(string Id, IReadOnlyList<string> Files);

public sealed record Attempt(int Number, string Worker, DateTimeOffset LeasedAt, DateTimeOffset? EndedAt, AttemptOutcome? Outcome, JobError? Error, RunRecord? Record);

/// <summary>
/// Why a queued job waits, and its place in the queue. <c>Until</c>, for <see cref="WaitingReason.ClientAway"/> alone: until
/// when the job waits for its client to come back and serve its files, after which it is cancelled; null for other
/// reasons, from an older server, and while the server hasn't yet seen since when the client is away.
/// </summary>
public sealed record Waiting([property: JsonConverter(typeof(WaitingReasonConverter))] WaitingReason Reason, int Position, DateTimeOffset? Until = null);

/// <summary>
/// Reads a waiting reason, and one this client doesn't know as <see cref="WaitingReason.Other"/>: a newer server may give
/// a new reason, which must not stop an older client from reading its jobs.
/// </summary>
internal sealed class WaitingReasonConverter : JsonConverter<WaitingReason>
{
    public override WaitingReason Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetString() is { } text && !int.TryParse(text, out _) && Enum.TryParse<WaitingReason>(text, ignoreCase: true, out var reason) && reason != WaitingReason.Other ? reason : WaitingReason.Other;

    public override void Write(Utf8JsonWriter writer, WaitingReason value, JsonSerializerOptions options) => writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));
}

/// <summary>
/// A job as the server holds it: its todos, each input and output by hash. <c>ClientAwaySeconds</c>: how long it waits for
/// its client once the client has gone, while only that client has its input files, as posted
/// (<see cref="JobOptions.ClientAwaySeconds"/>); null when it takes its tAIvern's setting. <c>TimeoutSeconds</c>: how long
/// each todo may run. <c>Error</c>: why it failed, or why the server cancelled it; null when someone cancelled it. A job
/// whose todos all failed failed, with the first todo's error, and keeps its result.
/// </summary>
public sealed record Job(
    string Id, string Pool, string AccountId, string KeyId, string Kind, IReadOnlyList<Todo> Todos, string? Model, int? ModelVersion, Requirements Requirements, Priority Priority, int? TimeoutSeconds, int MaxAttempts, string? IdempotencyKey,
    JobState State, string? Worker, DateTimeOffset? LeaseExpiresAt, Progress? Progress, JobResult? Result, JobError? Error, Waiting? Waiting, IReadOnlyList<Attempt> Attempts, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? EndedAt,
    int? ClientAwaySeconds = null)
{
    /// <summary>Words to find it by, as posted (<see cref="JobOptions.Tags"/>).</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Until when the pool's store keeps the ended job's input and output files, unless another job or a model version still names them; null while it is open. After that its files may be gone (<c>gone</c>), and the job, which keeps their hashes, can't be replayed from the store.</summary>
    public FilesKeptUntil? KeptUntil { get; init; }

    [JsonIgnore] public bool Ended => State is JobState.Succeeded or JobState.Failed or JobState.Cancelled;
}

/// <summary>Until when the pool's store keeps an ended job's input files, and its output files, by the pool's times.</summary>
public sealed record FilesKeptUntil(DateTimeOffset Inputs, DateTimeOffset Outputs);

/// <summary>The states a job can be in while it is still open: those it ends from.</summary>
public static class JobStates
{
    /// <summary>Queued, leased and running: the jobs a quest giver that started again may still follow or cancel.</summary>
    public static IReadOnlyList<JobState> Open { get; } = [JobState.Queued, JobState.Leased, JobState.Running];
}

/// <summary>A job without its todos, result and attempts, but with how many todos it has, as <see cref="TaivernsClient.ListAsync(IEnumerable{JobState}?, IEnumerable{string}?, CancellationToken)"/> gives it; <see cref="TaivernsClient.FindAsync"/> gets the whole of it.</summary>
public sealed record JobSummary(
    string Id, string AccountId, string KeyId, string Kind, string? Model, int? ModelVersion, Requirements Requirements, Priority Priority, int TodoCount, JobState State, string? Worker, int AttemptCount, int MaxAttempts, Progress? Progress, JobError? Error, Waiting? Waiting, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? EndedAt)
{
    /// <summary>Words to find it by, as posted (<see cref="JobOptions.Tags"/>).</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    [JsonIgnore] public bool Ended => State is JobState.Succeeded or JobState.Failed or JobState.Cancelled;
}

/// <summary>What <c>GET /pools/{pool}/jobs</c> gives: a page of jobs, newest first, and the job to ask for the next page before; null on the last.</summary>
internal sealed record JobPage(IReadOnlyList<JobSummary> Jobs, string? Next);

/// <summary>What <c>POST /pools/{pool}/jobs</c> takes. Null fields are left out, and take the server's defaults.</summary>
internal sealed record PostJobRequest(string Kind, IReadOnlyList<Todo> Todos, string? Model, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Requirements? Requirements, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Priority? Priority, int? TimeoutSeconds, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxAttempts, string? IdempotencyKey, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ClientAwaySeconds, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Tags);

/// <summary>What <c>GET /pools/{pool}/events</c> sends of a job the client follows: its state now and at each change, progress, then the end.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(JobStateEvent), "state")]
[JsonDerivedType(typeof(JobProgressEvent), "progress")]
[JsonDerivedType(typeof(JobEndEvent), "end")]
public abstract record JobEvent;

public sealed record JobStateEvent(Job Job) : JobEvent;

public sealed record JobProgressEvent(string JobId, int Attempt, Progress Progress) : JobEvent;

public sealed record JobEndEvent(Job Job) : JobEvent;

/// <summary>One file of a model version, by sha256. <see cref="Url"/> says where to download it, such as a model hub; null when it is in the pool's file store.</summary>
public sealed record ModelFile(string Role, string Sha256, long Size, string? Url = null)
{
    /// <summary>
    /// Its path in the version's folder on a peon, relative, with "/" between folders ("onnx/model.onnx", "tokenizer.json"),
    /// where files that find each other by name find each other (CONTEXT.md, decision 54). A version names all its files or
    /// none: null in one that names none, as one added before files had names.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }
}

/// <summary>A file of this machine for a model version, with its path in the version's folder on a peon, its own name when null.</summary>
public sealed record LocalModelFile(string Role, FileInfo File, string? Path = null);

/// <summary>A version of one of the pool's models: the plugin that runs it, at least at <see cref="PluginVersion"/>, and its files.</summary>
public sealed record ModelVersion(string Name, int Version, string Plugin, string? PluginVersion, IReadOnlyList<string> Kinds, IReadOnlyList<ModelFile> Files, Requirements Requirements, string? Licence, JsonNode? Defaults, string? Source, string? AccountId, string? KeyId, DateTimeOffset CreatedAt);

/// <summary>One of the pool's models: its name points at <see cref="Current"/>, one of its versions.</summary>
public sealed record Model(string Name, ModelVersion Current, int Versions, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A version to add to a model. A file with no url must be in the pool's file store: <see cref="TaivernsClient.AddLocalModelAsync(string, IReadOnlyList{LocalModelFile}, NewModelVersion, Action{string}?, CancellationToken)"/> uploads them.</summary>
public sealed record NewModelVersion(
    string Plugin, IReadOnlyList<string> Kinds, IReadOnlyList<ModelFile> Files, string? PluginVersion = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Requirements? Requirements = null, string? Licence = null, JsonNode? Defaults = null, string? Source = null);

internal sealed record SetCurrentVersionRequest(int Version);

internal sealed record UploadRequest(string Sha256, long Size);

internal sealed record UploadPart(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers, long Offset, long Length);

internal sealed record UploadCompletion(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers);

internal sealed record UploadPlan(IReadOnlyList<UploadPart> Parts, UploadCompletion? Complete, DateTimeOffset ExpiresAt);

internal sealed record UploadResponse(string Sha256, bool Exists, UploadPlan? Upload);

internal sealed record CompletedPart(int PartNumber, string Etag);

internal sealed record CompleteUploadRequest(IReadOnlyList<CompletedPart> Parts);

internal sealed record ErrorBody(string Code, string Message);

internal sealed record ErrorResponse(ErrorBody Error);
