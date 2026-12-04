// The wire types of tAIverns' API that a quest giver (and the worker) reads and writes. They follow the server's own types
// in npm/shared, which are the reference for the protocol (CONTEXT.md, decision 20); the contract tests hold them to it.
// Plain words throughout: a tAIvern is a pool, a quest is a job, a peon is a worker, a patron is an account.
// Enums go on the wire in camelCase (Wire.Json).

using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Taiverns.Client;

public enum JobState { Queued, Leased, Running, Succeeded, Failed, Cancelled }

public enum PriorityClass { Interactive, Batch }

public enum AttemptOutcome { Succeeded, Failed, Lost, TimedOut, Cancelled }

public enum WaitingReason { NoWorkers, NoPlugin, Requirements, Busy }

/// <summary>Interactive jobs go before batch ones; within a class, a higher value goes first.</summary>
public sealed record Priority(PriorityClass Class, int Value)
{
    public static Priority Batch { get; } = new(PriorityClass.Batch, 0);
    public static Priority Interactive { get; } = new(PriorityClass.Interactive, 0);
}

/// <summary>What a worker's machine must have, matched against its totals. Null fields ask nothing.</summary>
public sealed record Requirements([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Gpu = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? VramGb = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RamGb = null);

/// <summary>Progress, as a worker reports it. The preview is a file, by sha256 (CONTEXT.md, decision 13).</summary>
public sealed record Progress(string? Stage = null, int? Step = null, int? Steps = null, string? Message = null, string? Preview = null)
{
    public override string ToString() => string.Join(" ", new[] { Stage, Step is null ? null : Steps is null ? $"{Step}" : $"{Step}/{Steps}", Message }.Where(part => part is not null));
}

/// <summary>A job's result, its loot: the kind's own output, and output files by sha256.</summary>
public sealed record JobResult(JsonNode? Output, IReadOnlyList<string> Files);

/// <summary>Why a job or an attempt failed. The code is a plugin's own, or the server's ("lost", "lostTwice", "timedOut").</summary>
public sealed record JobError(string? Code, string Message, bool Retryable);

/// <summary>What a worker records of a run, so that it can be replayed and checked (DESIGN.md, principle 5).</summary>
public sealed record RunRecord(string Plugin, string WorkerVersion, RecordedModel? Model, long? Seed, JsonNode? Parameters, IReadOnlyDictionary<string, long> Timings);

public sealed record RecordedModel(string Id, IReadOnlyList<string> Files);

public sealed record Attempt(int Number, string Worker, DateTimeOffset LeasedAt, DateTimeOffset? EndedAt, AttemptOutcome? Outcome, JobError? Error, RunRecord? Record);

public sealed record Waiting(WaitingReason Reason, int Position);

/// <summary>A job as the server holds it.</summary>
public sealed record Job(
    string Id, string Pool, string AccountId, string KeyId, string Kind, JsonNode? Input, IReadOnlyList<string> Files, string? Model, Requirements Requirements, Priority Priority, int? TimeoutSeconds, int MaxAttempts, string? IdempotencyKey,
    JobState State, string? Worker, DateTimeOffset? LeaseExpiresAt, Progress? Progress, JobResult? Result, JobError? Error, Waiting? Waiting, IReadOnlyList<Attempt> Attempts, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? EndedAt)
{
    [JsonIgnore] public bool Ended => State is JobState.Succeeded or JobState.Failed or JobState.Cancelled;
}

/// <summary>What <c>POST /pools/{pool}/jobs</c> takes. Null fields are left out, and take the server's defaults.</summary>
internal sealed record PostJobRequest(string Kind, JsonNode? Input, IReadOnlyList<string> Files, string? Model, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Requirements? Requirements, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Priority? Priority, int? TimeoutSeconds, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxAttempts, string? IdempotencyKey);

/// <summary>What <c>GET /pools/{pool}/jobs/{id}/events</c> sends: the state now and at each change, progress, then the end.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(JobStateEvent), "state")]
[JsonDerivedType(typeof(JobProgressEvent), "progress")]
[JsonDerivedType(typeof(JobEndEvent), "end")]
public abstract record JobEvent;

public sealed record JobStateEvent(Job Job) : JobEvent;

public sealed record JobProgressEvent(string JobId, int Attempt, Progress Progress) : JobEvent;

public sealed record JobEndEvent(Job Job) : JobEvent;

internal sealed record UploadRequest(string Sha256, long Size);

internal sealed record UploadLink(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

internal sealed record UploadResponse(string Sha256, bool Exists, UploadLink? Upload);

internal sealed record ErrorBody(string Code, string Message);

internal sealed record ErrorResponse(ErrorBody Error);
