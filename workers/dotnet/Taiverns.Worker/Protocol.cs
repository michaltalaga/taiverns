// The messages of a worker's WebSocket to a pool (GET /pools/{pool}/workers/connect), and its reports. They follow the
// server's types in server/shared, the reference for the protocol (CONTEXT.md, decision 20).

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Taiverns.Client;

namespace Taiverns.Worker;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(RegisterMessage), "register")]
[JsonDerivedType(typeof(ReadyMessage), "ready")]
[JsonDerivedType(typeof(HeartbeatMessage), "heartbeat")]
[JsonDerivedType(typeof(BusyMessage), "busy")]
[JsonDerivedType(typeof(DeclineMessage), "decline")]
[JsonDerivedType(typeof(SignalMessage), "signal")]
internal abstract record WorkerMessage;

public sealed record PluginDeclaration(string Name, string Version, IReadOnlyList<string> Kinds, IReadOnlyList<FileRole> Roles);

public sealed record CacheUse(long UsedBytes, long BudgetBytes);

/// <summary>
/// How the worker registers. <c>Protocol</c>: the version of the protocol it speaks, which the server must speak too:
/// <see cref="TaivernsWorker.Protocol"/>. <c>ServesPage</c>: whether it answers what its user asks of its page on the
/// dashboard (<see cref="PageRequestMessage"/>).
/// </summary>
internal sealed record RegisterMessage(int Protocol, string WorkerVersion, IReadOnlyList<PluginDeclaration> Plugins, Machine Machine, IReadOnlyList<string> LoadedFiles, IReadOnlyList<string> FilesOnDisk, CacheUse? Cache, bool DownloadsModels, bool ServesPage) : WorkerMessage;

internal sealed record ReadyMessage : WorkerMessage;

internal sealed record HeartbeatJob(string Id, int Attempt, Progress? Progress);

internal sealed record HeartbeatMessage(HeartbeatJob? Job, IReadOnlyList<string> LoadedFiles, FreeMemory FreeMemory) : WorkerMessage;

internal sealed record BusyMessage : WorkerMessage;

internal sealed record DeclineMessage(string JobId, int Attempt) : WorkerMessage;

/// <summary>A signal for the client serving the job, which the server passes on as it is (<see cref="JobTransfer"/>).</summary>
internal sealed record SignalMessage(string JobId, int Attempt, JsonNode Signal) : WorkerMessage;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", IgnoreUnrecognizedTypeDiscriminators = true)]
[JsonDerivedType(typeof(RegisteredMessage), "registered")]
[JsonDerivedType(typeof(OfferMessage), "offer")]
[JsonDerivedType(typeof(CancelMessage), "cancel")]
[JsonDerivedType(typeof(ServerErrorMessage), "error")]
[JsonDerivedType(typeof(ClientSignalMessage), "signal")]
[JsonDerivedType(typeof(ClientAwayMessage), "clientAway")]
[JsonDerivedType(typeof(PoolsMessage), "pools")]
[JsonDerivedType(typeof(PageRequestMessage), "pageRequest")]
internal record ServerMessage;

internal sealed record RegisteredMessage(string WorkerId, double LeaseSeconds) : ServerMessage;

/// <summary>The model version a job runs with: the plugin it needs, and its files to fetch by hash.</summary>
internal sealed record OfferedModel(string Name, int Version, string Plugin, string? PluginVersion, IReadOnlyList<Client.ModelFile> Files, JsonNode? Defaults);

/// <summary>A job offered to the worker: its todos, each input and its files by hash. <c>DeadlineAt</c>: the job's time limit for each todo, from the offer.</summary>
internal sealed record JobOffer(string Id, string Kind, IReadOnlyList<Client.Todo> Todos, OfferedModel? Model, Requirements Requirements, int Attempt, DateTimeOffset LeaseExpiresAt, DateTimeOffset? DeadlineAt);

internal sealed record OfferMessage(JobOffer Job) : ServerMessage;

internal sealed record CancelMessage(string JobId, int Attempt, string Reason) : ServerMessage;

internal sealed record ServerErrorMessage(string Code, string Message) : ServerMessage;

/// <summary>The pools the worker's key has joined, which it serves, sent whenever they change (CONTEXT.md, decision 60).</summary>
internal sealed record PoolsMessage(IReadOnlyList<string> Pools) : ServerMessage;

/// <summary>A signal from the client serving the job, passed on by the server.</summary>
internal sealed record ClientSignalMessage(string JobId, int Attempt, JsonNode Signal) : ServerMessage;

/// <summary>No client serves the job: none had a signal the worker sent, or the last one has gone.</summary>
internal sealed record ClientAwayMessage(string JobId, int Attempt) : ServerMessage;

/// <summary>
/// What the peon's own user asks of its page on the dashboard, passed on by the server (CONTEXT.md, decision 84). The
/// answer, a <see cref="Page.PageAnswer"/>, goes to <c>POST /pools/{pool}/workers/{worker}/page/{id}</c>.
/// </summary>
internal sealed record PageRequestMessage(string Id, string Method, string Path, JsonElement? Body = null) : ServerMessage;

/// <summary>The codes the server closes a worker's connection with, besides a plain close: <c>closeCodes</c> in server/shared.</summary>
internal static class CloseCodes
{
    /// <summary>Another connection opened to the pool with the worker's key, and took this one's place (CONTEXT.md, decision 65).</summary>
    public const int Replaced = 4000;
}

internal sealed record DoneRequest(int Attempt, Client.JobResult Result, RunRecord Record);

internal sealed record FailedRequest(int Attempt, JobError Error, RunRecord? Record);

/// <summary>A pool as <c>GET /pools/{pool}</c> names it, for people to read.</summary>
public sealed record NamedPool(string Id, string Name);

/// <summary><c>GET /pools/{pool}/queue</c>: what the pool's queued jobs need, the first of them in line order, with the model versions they run with.</summary>
public sealed record QueueView(int Count, IReadOnlyList<QueuedJob> Jobs, IReadOnlyList<Client.ModelVersion> Models);

/// <summary>A queued job, as a peon sees it: what it needs, and why it waits.</summary>
public sealed record QueuedJob(string Id, string Kind, ModelRef? Model, Requirements Requirements, Priority Priority, Waiting Waiting, DateTimeOffset CreatedAt);

/// <summary>A model's name and one of its versions.</summary>
public sealed record ModelRef(string Name, int Version)
{
    public override string ToString() => $"{Name}@{Version}";
}
