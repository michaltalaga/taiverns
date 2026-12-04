// The wire types of tAIverns' API: what quest givers, peons, patrons and admins send to the server and get back.
// The server and @taiverns/client share them; the server's code is the reference for the protocol (CONTEXT.md, decision 20).
// Plain words throughout: a tAIvern is a Pool, a quest is a Job, a peon is a Worker, a patron is an Account (CONTEXT.md, decisions 17 and 22).
// Jobs, files and workers' connections are under their pool: /pools/{pool}/jobs, /pools/{pool}/files, /pools/{pool}/workers/connect.

/** Any JSON value. A job's input and output are the kind's own JSON, which the server never reads. */
export type Json = null | boolean | number | string | Json[] | { [key: string]: Json };

/** A file's sha256, as 64 lowercase hex digits. Files never travel inside JSON: they are named by this everywhere. */
export type Sha256 = string;

/** An instant, as an ISO 8601 string in UTC, such as "2026-12-04T10:00:00.000Z". */
export type Instant = string;

/** The body of every error response: `{ "error": { "code": "notFound", "message": "…" } }`. */
export interface ErrorResponse {
    error: { code: ErrorCode; message: string };
}

export type ErrorCode =
    | "unauthorized" // 401: no key, or a key the server doesn't know or that was revoked
    | "forbidden" // 403: a key of the wrong role for this call, or a client key of another pool
    | "notFound" // 404: no such thing, or not the caller's (another account's job, a pool the caller isn't in, a file its pool doesn't hold)
    | "invalid" // 400: the request doesn't fit its type; the message names the field
    | "conflict" // 409: the job already ended in another way
    | "notLeased" // 409: the job (or this attempt of it) isn't leased to the calling worker any more; stop repeating the call
    | "missingFiles" // 400: files named in the request aren't in the file store
    | "hashMismatch" // 400: an upload's bytes don't have the sha256 it was named by
    | "tooLarge" // 413: a file too big to go through the server
    | "lengthRequired"; // 411: an upload without a Content-Length

// ---------------------------------------------------------------------------------------------------------------------
// Accounts, keys and pools. Every key belongs to an account and has one role; the admin key from the Cloudflare
// Worker's secret ADMIN_KEY belongs to none.

/**
 * What a key may do:
 * - client: post and follow jobs in its one pool (a quest giver);
 * - worker: run jobs in the pools its account belongs to (a peon), connecting to each pool it serves;
 * - account: act for its account (a patron): open pools, add members to the pools it owns, join public ones, make its own client and worker keys;
 * - admin: all of that, for any account.
 */
export type Role = "client" | "worker" | "account" | "admin";

/** A patron. `POST /accounts` and `GET /accounts`, for admins. */
export interface Account {
    id: string;
    name: string;
    createdAt: Instant;
}

export interface CreateAccountRequest {
    name: string;
}

/** A key, without its secret. `GET /accounts/{id}/keys`; `DELETE /accounts/{id}/keys/{keyId}` revokes one. A worker key's id is also its worker's id. */
export interface Key {
    id: string;
    accountId: string;
    role: Role;
    name: string;
    /** The pool a client key posts to; null for other roles. */
    pool: string | null;
    createdAt: Instant;
    revokedAt: Instant | null;
}

/** `POST /accounts/{id}/keys`, by an admin, or by the account's own account key (any role but admin). */
export interface CreateKeyRequest {
    role: Role;
    name: string;
    /** Required for a client key: a pool the account belongs to. */
    pool?: string;
}

/** The secret is shown once and stored only hashed: send it as `Authorization: Bearer <secret>`. */
export interface CreatedKey extends Key {
    secret: string;
}

/** A tAIvern: a group of patrons who share their jobs and their workers. Private (members only, added by its owner) or public (anyone may join). */
export interface Pool {
    id: string;
    name: string;
    ownerAccountId: string;
    public: boolean;
    createdAt: Instant;
}

/** `POST /pools`, by an account key (its account owns the pool) or an admin (who names the owner). The owner is the first member. */
export interface CreatePoolRequest {
    name: string;
    /** Default false. */
    public?: boolean;
    /** For admins only: the account that owns the pool. */
    ownerAccountId?: string;
}

/** `GET /pools/{pool}/members`; `POST /pools/{pool}/members` ({ accountId }) adds one, by the owner or an admin; `DELETE /pools/{pool}/members/{accountId}` removes one; `POST /pools/{pool}/join` joins a public pool. */
export interface Member {
    accountId: string;
    joinedAt: Instant;
}

export interface AddMemberRequest {
    accountId: string;
}

// ---------------------------------------------------------------------------------------------------------------------
// Jobs (quest givers), in a pool: /pools/{pool}/jobs.

/** queued ──offer──► leased ──first heartbeat──► running ──► succeeded | failed | cancelled; a lost or timed-out attempt goes back to queued. */
export type JobState = "queued" | "leased" | "running" | "succeeded" | "failed" | "cancelled";

/** Interactive jobs go before batch ones. Within a class, a higher value goes first. */
export type PriorityClass = "interactive" | "batch";

export interface Priority {
    class: PriorityClass;
    value: number;
}

/** What a worker's machine must have. Matched against the machine's totals, never its free memory. */
export interface Requirements {
    /** A GPU with one of these backends, such as ["cuda", "vulkan"]. */
    gpu?: string[];
    /** VRAM on one GPU (one with a listed backend, if `gpu` is given), in GB. */
    vramGb?: number;
    /** RAM on the machine, in GB. */
    ramGb?: number;
}

/** `POST /pools/{pool}/jobs`, with a client key of that pool. 201 with the new job, or 200 with the job already posted under the same idempotency key. */
export interface PostJobRequest {
    /** Such as "image.edit". A worker takes the job only if one of its plugins runs this kind. */
    kind: string;
    /** The kind's own input. Default null. */
    input?: Json;
    /** Input files, by sha256, uploaded to the pool beforehand. Default []. */
    files?: Sha256[];
    /** The model's id. A worker with it loaded is preferred, then one with it on disk. Default null: the job needs no model. */
    model?: string | null;
    /** Default {}. */
    requirements?: Requirements;
    /** Default { class: "batch", value: 0 }. */
    priority?: Priority;
    /** How long one attempt may run, from its offer. A timed-out attempt is cancelled and counts like a lost one. Default null: no limit. */
    timeoutSeconds?: number | null;
    /** How many attempts in all before the job fails. Default 3. */
    maxAttempts?: number;
    /** Posting again with the same key, from the same account, returns the job already posted. */
    idempotencyKey?: string | null;
}

/** Progress, as a worker reports it in a heartbeat. */
export interface Progress {
    stage: string | null;
    step: number | null;
    steps: number | null;
    message: string | null;
    /** A preview, uploaded like any other file (CONTEXT.md, decision 13). */
    preview: Sha256 | null;
}

/** A job's result: the loot. */
export interface JobResult {
    /** The kind's own output. */
    output: Json;
    /** Output files, by sha256, uploaded to the pool before the job is reported done. */
    files: Sha256[];
}

export interface JobError {
    /** A plugin's own code, or the server's: "lost", "lostTwice", "timedOut". */
    code: string | null;
    message: string;
    /** Whether another attempt may succeed. Plugin failures are final unless the plugin says otherwise. */
    retryable: boolean;
}

/** What a worker records of a run, so that it can be replayed and checked (DESIGN.md, principle 5). */
export interface RunRecord {
    /** The plugin's name. Plugins are built into the worker, so the worker's version says which plugin ran (CONTEXT.md, decision 21). */
    plugin: string;
    workerVersion: string;
    /** The model used, with the sha256 of each of its files. */
    model: { id: string; files: Sha256[] } | null;
    seed: number | null;
    /** The settings the plugin actually used, defaults included. */
    parameters: Json;
    /** Milliseconds by phase, such as { "load": 61000, "run": 120000 }. */
    timings: Record<string, number>;
}

/** succeeded, failed (by its plugin), lost (its lease expired, or its worker came back free), timedOut, or cancelled. */
export type AttemptOutcome = "succeeded" | "failed" | "lost" | "timedOut" | "cancelled";

/** One try at a job, by one worker. A job's record is its attempts: who ran it, how each ended, and what the worker recorded. */
export interface Attempt {
    number: number;
    worker: string;
    leasedAt: Instant;
    endedAt: Instant | null;
    outcome: AttemptOutcome | null;
    error: JobError | null;
    record: RunRecord | null;
}

/** `GET /pools/{pool}/jobs/{id}`, for the account that posted it, or an admin. */
export interface Job {
    id: string;
    /** The pool it was posted to: the tAIvern. */
    pool: string;
    accountId: string;
    /** The key that posted it: the quest giver. */
    keyId: string;
    kind: string;
    input: Json;
    files: Sha256[];
    model: string | null;
    requirements: Requirements;
    priority: Priority;
    timeoutSeconds: number | null;
    maxAttempts: number;
    idempotencyKey: string | null;
    state: JobState;
    /** The worker holding it while it is leased or running. */
    worker: string | null;
    leaseExpiresAt: Instant | null;
    progress: Progress | null;
    result: JobResult | null;
    error: JobError | null;
    attempts: Attempt[];
    createdAt: Instant;
    updatedAt: Instant;
    endedAt: Instant | null;
}

/** What `GET /pools/{pool}/jobs/{id}/events` (a WebSocket) sends: the job's state now and at each change, its progress, then its end, after which the server closes the socket. */
export type JobEvent =
    | { type: "state"; job: Job }
    | { type: "progress"; jobId: string; attempt: number; progress: Progress }
    | { type: "end"; job: Job };

// ---------------------------------------------------------------------------------------------------------------------
// Workers (peons). A worker opens `GET /pools/{pool}/workers/connect`, a WebSocket, with its worker key, to each pool it
// serves (pools its account belongs to), and keeps them open. Over each it registers, says when it is free or busy, is
// offered a job with a lease, and renews the lease with heartbeats. Each connection starts unregistered: register first,
// also after a reconnect mid-job.
// A worker runs one job at a time across all its pools: once it takes a job from one pool, it says `busy` to the others,
// and declines an offer that crossed its `busy`. Once the job's outcome is accepted, it says `ready` to all of them.
// A job's outcome goes over HTTP (`POST /pools/{pool}/jobs/{id}/done` or `/failed`), repeated until accepted.

/** A plugin the worker has turned on. Plugins are built into the worker and have no version of their own. */
export interface Plugin {
    name: string;
    kinds: string[];
}

export interface Gpu {
    name: string;
    /** Such as ["cuda", "vulkan"]. */
    backends: string[];
    vramTotalGb: number;
    vramFreeGb: number;
}

export interface Machine {
    gpus: Gpu[];
    ramTotalGb: number;
    ramFreeGb: number;
}

/** Free memory now: RAM, and VRAM on each GPU in the order of `Machine.gpus`. */
export interface FreeMemory {
    ramGb: number;
    vramGb: number[];
}

/** Sent first, and again whenever the plugins or the models on disk change. Answered with `registered`. */
export interface RegisterMessage {
    type: "register";
    workerVersion: string;
    plugins: Plugin[];
    machine: Machine;
    /** The model loaded, by id. */
    loadedModel: string | null;
    /** The models whose files are all in the worker's cache, by id. */
    modelsOnDisk: string[];
}

/**
 * The worker holds no job and wants one. Answered with an `offer`, or with `waiting` (an offer then comes when a job does).
 * Any job still leased to the worker is taken as lost, so report a job's outcome before saying ready.
 */
export interface ReadyMessage {
    type: "ready";
}

/** Every few seconds, idle or not. With a job, it renews the lease and carries progress. Answered with `heartbeatAck`, after a `cancel` if the job isn't the worker's any more. */
export interface HeartbeatMessage {
    type: "heartbeat";
    job: { id: string; attempt: number; progress: Progress | null } | null;
    loadedModel: string | null;
    freeMemory: FreeMemory;
}

/** The worker took a job from another pool: no offers until it says ready. Answered with `busyAck`. */
export interface BusyMessage {
    type: "busy";
}

/** The worker turns down an offer, because it took a job from another pool meanwhile. The job goes back on the board at once, with no attempt counted. Answered with `declineAck`. */
export interface DeclineMessage {
    type: "decline";
    jobId: string;
    attempt: number;
}

export type WorkerMessage = RegisterMessage | ReadyMessage | HeartbeatMessage | BusyMessage | DeclineMessage;

/** A job leased to a worker: everything it needs to run it. */
export interface JobOffer {
    id: string;
    kind: string;
    input: Json;
    files: Sha256[];
    model: string | null;
    requirements: Requirements;
    attempt: number;
    leaseExpiresAt: Instant;
    /** When the attempt times out, if the job has a timeout. */
    deadlineAt: Instant | null;
}

/** Why a worker must stop a job: the quest giver cancelled it, it timed out, or its lease is no longer the worker's. */
export type CancelReason = "cancelled" | "timedOut" | "lost";

export type ServerMessage =
    | { type: "registered"; workerId: string; leaseSeconds: number }
    | { type: "offer"; job: JobOffer }
    | { type: "waiting" }
    | { type: "heartbeatAck"; lease: { jobId: string; attempt: number; expiresAt: Instant } | null }
    | { type: "busyAck" }
    | { type: "declineAck" }
    | { type: "cancel"; jobId: string; attempt: number; reason: CancelReason }
    | { type: "error"; code: ErrorCode; message: string };

/** `POST /pools/{pool}/jobs/{id}/done`, with the worker key. 200 with the job, also on a repeat; 409 notLeased when the attempt isn't the worker's any more. */
export interface DoneRequest {
    attempt: number;
    result: JobResult;
    record: RunRecord;
}

/** `POST /pools/{pool}/jobs/{id}/failed`, with the worker key. 200 with the job, also on a repeat; 409 notLeased when the attempt isn't the worker's any more. */
export interface FailedRequest {
    attempt: number;
    error: { message: string; code?: string | null; retryable?: boolean };
    record?: RunRecord | null;
}

// ---------------------------------------------------------------------------------------------------------------------
// Files, by sha256, held per pool (DESIGN.md, "Files"). R2 stores each file once, but a pool holds a file only once it
// was uploaded to that pool, and only that pool's keys can learn that it holds it or read it:
// `HEAD /pools/{pool}/files/{sha256}` and `GET /pools/{pool}/files/{sha256}`.

/** `POST /pools/{pool}/files`, with a client or worker key: ask to upload a file. */
export interface UploadRequest {
    sha256: Sha256;
    /** In bytes. */
    size: number;
}

/** Where to send the bytes: send exactly this request (method, url, headers), with no key. The link may point elsewhere one day (presigned R2 links); the client doesn't change. */
export interface UploadLink {
    method: "PUT";
    url: string;
    headers: Record<string, string>;
    expiresAt: Instant;
}

/** `exists` true: the pool already holds the file, and `upload` is null. A file another pool holds is uploaded again: the upload proves the bytes. */
export interface UploadResponse {
    sha256: Sha256;
    exists: boolean;
    upload: UploadLink | null;
}
