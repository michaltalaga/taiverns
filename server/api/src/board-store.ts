// A pool's board's storage, behind a small interface (CONTEXT.md, decision 4): the pool's Durable Object keeps it in
// its SQLite storage (sqlite-board-store.ts), and a build on Node and PostgreSQL would implement the same interface.
//
// The board calls the store from one operation at a time. In the Durable Object each operation runs in one turn, so its
// writes land together; a PostgreSQL store would run each board operation in one transaction, one at a time per pool.
// Instants are milliseconds since the epoch.

import type { AccountStoreKind, AttemptOutcome, CacheUse, Json, JobError, JobFilters, JobResult, JobState, KeepTimes, KeptFor, Machine, ModelFile, Plugin, Priority, Progress, Requirements, RunRecord, Sha256, StatsTally, StorageProblem, Todo, WorkerStats } from "@taiverns/shared";
import type { S3Credentials } from "./presign";

export interface JobRow {
    id: string;
    /** The order jobs were posted in, for first come, first served among equals. Set by the store. */
    seq: number;
    poolId: string;
    accountId: string;
    keyId: string;
    kind: string;
    /** Its work, todo by todo: each todo's input document and input files, by sha256. */
    todos: Todo[];
    /** The model's name, as posted. */
    model: string | null;
    /** The model version the name was resolved to when the job was posted, as it was then. */
    modelVersion: ModelVersionRow | null;
    /** The job's own requirements over the model version's. */
    requirements: Requirements;
    priority: Priority;
    timeoutSeconds: number | null;
    maxAttempts: number;
    idempotencyKey: string | null;
    /** Words to find it by, as posted. */
    tags: string[];
    /**
     * How long the job waits for its client once the client has gone, while only that client has its input files, as its
     * client posted it; null to take the pool's setting (`SettingsRow`), or else the server's default.
     */
    clientAwaySeconds: number | null;
    /**
     * When the job is cancelled if it is still queued and still waits for its client then: its time to wait after the last
     * client serving it went, or after the post if none came. Null while a client serves it, or no client need serve it.
     */
    clientAwayEndsAt: number | null;
    state: JobState;
    /** How many attempts have started. */
    attempts: number;
    /** The worker holding the job while it is leased or running. */
    workerId: string | null;
    /** The worker of its latest attempt, kept after that attempt ends; null before any worker took it. */
    lastWorkerId: string | null;
    /** When its latest attempt was leased, kept once the job ends with it; null while the job is queued, and once it ended queued. */
    startedAt: number | null;
    leaseExpiresAt: number | null;
    /** When the attempt in progress times out, if the job has a timeout: its timeout for each todo, from the offer. */
    deadlineAt: number | null;
    progress: Progress | null;
    result: JobResult | null;
    error: JobError | null;
    createdAt: number;
    updatedAt: number;
    endedAt: number | null;
    /**
     * When a person deleted the ended job (CONTEXT.md, decision 71): it is gone from every list and view, and its files
     * from the store once nothing else names them, but its row and attempts stay as its record. Set by `deleteJob` alone.
     */
    deletedAt: number | null;
}

export interface AttemptRow {
    jobId: string;
    number: number;
    workerId: string;
    leasedAt: number;
    endedAt: number | null;
    outcome: AttemptOutcome | null;
    error: JobError | null;
    record: RunRecord | null;
}

/** A worker serving this pool, keyed by its worker key's id. Registration is per connection: a new connection clears it. */
export interface WorkerRow {
    id: string;
    accountId: string;
    /** The open connection, or null while the worker is away. */
    connectionId: string | null;
    /** The worker's version, which also says what its built-in plugins are; null until it registers. */
    version: string | null;
    /** The plugins it turned on, declared on this connection; null until it registers. */
    plugins: Plugin[] | null;
    machine: Machine | null;
    /** The files of the model it has loaded. */
    loadedFiles: Sha256[];
    /** The model files in its cache. */
    filesOnDisk: Sha256[];
    cache: CacheUse | null;
    /** Whether it downloads the files of a job's model that it lacks: if not, it takes only jobs whose model files it has. */
    downloadsModels: boolean;
    /** Whether it answers what its own user asks of its page. */
    servesPage: boolean;
    /** When it last said it was free; null while it is busy, here or in another pool, or hasn't said so. */
    readySince: number | null;
    lastSeenAt: number;
}

/** A file the pool holds: R2 stores the bytes once for all pools. */
export interface FileRow {
    sha256: Sha256;
    size: number;
    addedAt: number;
}

/** How a job names a file: as one of its inputs (an input document or file), or of its outputs (an output document or file). */
export type JobFileRole = "input" | "output";

/** A file the pool holds, with until when something names it (DESIGN.md, "Files", "Deleting files"). */
export interface KeptFileRow {
    sha256: Sha256;
    size: number;
    /** When its last name runs out; null while something names it with no end: an open job, or a model version not removed. */
    keptUntil: number | null;
    /** The name that runs out last. */
    keptFor: KeptFor;
}

/** Which files to list, by `KeepTimes` counted from `since` for jobs that ended before it. */
export interface KeptFileQuery {
    times: KeepTimes;
    /** When the board first deleted files: a job that ended before counts from then. */
    since: number;
    /** Only this file; null for every one. */
    sha256: Sha256 | null;
    /** Only the files whose names all ran out by then; null for every one. */
    dueBy: number | null;
    /** The first so many, soonest due first; null for all. */
    limit: number | null;
}

/** A file the pool deleted from its store. */
export interface DeletedFileRow {
    sha256: Sha256;
    size: number;
    deletedAt: number;
    keptFor: KeptFor;
}

/** What the board keeps of its deleting: one row. */
export interface StorageStateRow {
    /** When the board was made, or updated to delete files: a job that ended before counts from then. */
    since: number;
    /** The id of the board's mark in its bucket, `taiverns/claims/<id>`. */
    claimId: string;
    /** The store the mark was put in, by where it is (store-providers.ts, storePlace); null while it is in none. */
    claimedStore: string | null;
    /** When the mark was put there; null while it is in none. */
    claimedAt: number | null;
    /** Every file the board deleted, and their bytes. */
    deletedFiles: number;
    deletedBytes: number;
    /** Why the board deleted nothing when it last tried; null when it could. */
    problem: StorageProblem | null;
    /** When the board sweeps its store next; null while nothing will be due. */
    sweepAt: number | null;
}

/** How a worker's attempts at the pool's jobs ended, keyed by the worker's id. */
export interface WorkerStatsRow extends WorkerStats {
    workerId: string;
}

/** The attempts that ended on one day alike (`StatsTally`), the day counted since the epoch, in UTC. */
export interface AttemptTallyRow extends Omit<StatsTally, "day"> {
    day: number;
}

/** A page of the pool's jobs, newest first. */
export interface JobQuery {
    /** Only jobs in these states; null for all. */
    states: readonly JobState[] | null;
    /** Only jobs of this kind; null for any. */
    kind: string | null;
    /** Only jobs run with this model, by its name; null for any. */
    model: string | null;
    /** Only jobs that carry every one of these tags; empty for any job. */
    tags: readonly string[];
    /** Only jobs this worker holds, or ran the last attempt of once they ended; null for any job. */
    workerId: string | null;
    /** Only jobs this account posted; null for every account's. */
    accountId: string | null;
    /** Only jobs posted before this `seq`; null to start at the newest. */
    beforeSeq: number | null;
    limit: number;
}

/** A link to upload one file to the pool, by a hash of its token. */
export interface UploadRow {
    tokenHash: string;
    sha256: Sha256;
    size: number;
    accountId: string | null;
    expiresAt: number;
    /** How the bytes go to the store: in one request, presigned, or in parts. Both end with a call to complete. */
    method: "presigned" | "multipart";
    /** Where the bytes go in the pool's store. */
    objectKey: string;
    /** The store's id for a multipart upload. */
    multipartId: string | null;
    /** The size of each part but the last, for a multipart upload. */
    partBytes: number | null;
}

/** The store the pool's owner connected (CONTEXT.md, decisions 36 and 62), as its provider opens it; a pool has at most one. */
export type StoreConfigRow = StoreConfig & { connectedAt: number };

/** A store, as its provider opens it (store-providers.ts): a bucket and its key, or a folder in an account and its tokens. */
export type StoreConfig = BucketConfig | AccountConfig;

export interface BucketConfig extends S3Credentials {
    kind: "s3";
}

/** A folder of the pool's own in an account its owner signed in to. */
export interface AccountConfig {
    kind: AccountStoreKind;
    /** The account, as its provider named it; null when it named none. */
    account: string | null;
    /** The provider's id for the pool's folder. */
    folderId: string;
    /** The folder, as its owner finds it in the account. */
    folder: string;
    refreshToken: string;
    accessToken: string;
    /** When the access token stops working. */
    accessExpiresAt: number;
}

/** A sign-in to an account, begun by the pool's owner, which the provider ends by sending the browser back with the state. */
export interface StoreAuthorizationRow {
    /** The sha256 of the state the provider sends back. */
    stateHash: string;
    kind: AccountStoreKind;
    /** Where the provider sends the browser back, which the code is redeemed with. */
    redirectUri: string;
    expiresAt: number;
    /** How it ended, once the browser came back; null until then. A browser that comes back again is told the same. */
    outcome: StoreSignIn | null;
}

/** How a sign-in to an account for the pool's store ended: connected, or why not. */
export type StoreSignIn = { connected: true } | { connected: false; message: string };

/** The pool's settings, which its owner changes. A null is the server's default. */
export interface SettingsRow {
    /** How long a job waits for its client once the client has gone, while only that client has its input files, unless the job says. */
    clientAwaySeconds: number | null;
    /** How long the pool's store keeps a job's inputs, its outputs and a removed model version's files (`PoolSettings`). */
    keepInputsSeconds: number | null;
    keepOutputsSeconds: number | null;
    keepModelFilesSeconds: number | null;
}

/** A model of the pool: its name, and the version the name points at. */
export interface ModelRow {
    name: string;
    current: number;
    createdAt: number;
    updatedAt: number;
}

/** A version of a model. Never changed once added; when removed, it stays as a record, which the store lists no more. */
export interface ModelVersionRow {
    name: string;
    version: number;
    plugin: string;
    pluginVersion: string | null;
    kinds: string[];
    files: ModelFile[];
    requirements: Requirements;
    licence: string | null;
    defaults: Json;
    source: string | null;
    accountId: string | null;
    keyId: string | null;
    createdAt: number;
}

export interface BoardStore {
    /** Stores a new job and returns it with its `seq`. */
    insertJob(job: Omit<JobRow, "seq" | "deletedAt">): Promise<JobRow>;
    updateJob(job: JobRow): Promise<void>;
    /** A job, a deleted one too. */
    getJob(id: string): Promise<JobRow | null>;
    /**
     * Deletes the ended job at `at`: it no longer counts or lists, its idempotency key is free for a new job, and the files
     * it named are kept for it until `at` alone. Its row stays, as its record.
     */
    deleteJob(id: string, at: number): Promise<void>;
    /** A job that isn't deleted, by the idempotency key its account posted it with. */
    getJobByIdempotencyKey(accountId: string, idempotencyKey: string): Promise<JobRow | null>;
    /** Queued jobs, in the order they were posted. */
    listQueuedJobs(): Promise<JobRow[]>;
    /** The job leased to or running on a worker, if any. */
    getActiveJob(workerId: string): Promise<JobRow | null>;
    /** Leased or running jobs whose lease or deadline is at or before `now`. */
    listDueJobs(now: number): Promise<JobRow[]>;
    /** Queued jobs whose `clientAwayEndsAt` is at or before `now`, in the order they were posted. */
    listClientAwayEnded(now: number): Promise<JobRow[]>;
    /** The earliest lease expiry or deadline among leased and running jobs, or `clientAwayEndsAt` among queued ones. */
    nextDue(): Promise<number | null>;
    /** Leased and running jobs, in the order they were posted. */
    listActiveJobs(): Promise<JobRow[]>;
    /** Jobs that aren't deleted, newest first. */
    listJobs(query: JobQuery): Promise<JobRow[]>;
    /** The kinds, models and tags of the jobs that aren't deleted, each once, in order. */
    listJobFilters(): Promise<JobFilters>;
    /** How many jobs that aren't deleted are in each state; a state with none may be missing. */
    countJobs(): Promise<Partial<Record<JobState, number>>>;
    /** How many jobs that aren't deleted ended at or after `since`, by their state; a state with none may be missing. */
    countEndedSince(since: number): Promise<Partial<Record<JobState, number>>>;

    insertAttempt(attempt: AttemptRow): Promise<void>;
    updateAttempt(attempt: AttemptRow): Promise<void>;
    deleteAttempt(jobId: string, number: number): Promise<void>;
    getAttempt(jobId: string, number: number): Promise<AttemptRow | null>;
    listAttempts(jobId: string): Promise<AttemptRow[]>;
    /** How each worker's ended attempts ended; a worker with none may be missing. */
    workerStats(): Promise<WorkerStatsRow[]>;
    /** The ended attempts, tallied by day and alike (`AttemptTallyRow`), from the day `sinceDay` on, or every day for null. */
    attemptTallies(sinceDay: number | null): Promise<AttemptTallyRow[]>;

    putWorker(worker: WorkerRow): Promise<void>;
    getWorker(id: string): Promise<WorkerRow | null>;
    /** Workers that are connected, registered and free, longest waiting first. */
    listReadyWorkers(): Promise<WorkerRow[]>;
    /** Every worker that has connected to the pool. */
    listWorkers(): Promise<WorkerRow[]>;
    /** Every attempt of worker `from`, ended or not, becomes worker `to`'s, with its tallies, and `from` is forgotten. */
    moveRuns(from: string, to: string): Promise<void>;

    putFile(file: FileRow): Promise<void>;
    /** Of these hashes, the ones the pool doesn't hold. */
    missingFiles(hashes: readonly Sha256[]): Promise<Sha256[]>;
    /** The number of files the pool holds, and their bytes. */
    fileTotals(): Promise<{ files: number; bytes: number }>;
    /** The job names these files, as its inputs or its outputs. Naming one again changes nothing. */
    addJobFiles(jobId: string, hashes: readonly Sha256[], role: JobFileRole): Promise<void>;
    /** The files the pool holds, with until when something names them, soonest due first, then those named with no end. */
    listKeptFiles(query: KeptFileQuery): Promise<KeptFileRow[]>;
    /** The pool no longer holds the file, deleted for `keptFor`: returns it as it was, or null when the pool didn't hold it. */
    forgetFile(sha256: Sha256, deletedAt: number, keptFor: KeptFor): Promise<FileRow | null>;
    /** Holds again a file forgotten at `deletedAt` whose bytes the store wouldn't delete, as if it never was. */
    restoreFile(file: FileRow, deletedAt: number): Promise<void>;
    deletedFile(sha256: Sha256): Promise<DeletedFileRow | null>;
    /** The files deleted most recently, newest first. */
    listDeletedFiles(limit: number): Promise<DeletedFileRow[]>;
    /** Forgets the files deleted before `before`: a read of one then finds nothing rather than a file deleted. */
    pruneDeletedFiles(before: number): Promise<void>;
    getStorageState(): Promise<StorageStateRow>;
    putStorageState(state: StorageStateRow): Promise<void>;

    insertUpload(upload: UploadRow): Promise<void>;
    getUpload(tokenHash: string): Promise<UploadRow | null>;
    deleteUpload(tokenHash: string): Promise<void>;
    /** Deletes the upload links that expired by `now`, but for those in parts with `keepMultipart`, whose parts the store holds until they are aborted. */
    deleteUploadsExpiredBy(now: number, keepMultipart: boolean): Promise<void>;
    /** Uploads in parts whose links expired by `now`, the oldest first. */
    listExpiredMultipartUploads(now: number, limit: number): Promise<UploadRow[]>;
    /** When the next link of an upload in parts expires; null for none. */
    nextMultipartExpiry(): Promise<number | null>;

    getStoreConfig(): Promise<StoreConfigRow | null>;
    /** Connects the store, in place of any connected before; or keeps the same store's tokens renewed. */
    putStoreConfig(config: StoreConfigRow): Promise<void>;
    deleteStoreConfig(): Promise<void>;
    insertStoreAuthorization(authorization: StoreAuthorizationRow): Promise<void>;
    /** The sign-in by its state's hash, if it hasn't expired by `now`; the expired ones go. */
    getStoreAuthorization(stateHash: string, now: number): Promise<StoreAuthorizationRow | null>;
    /** The sign-in ended so. */
    endStoreAuthorization(stateHash: string, outcome: StoreSignIn): Promise<void>;

    /** All null while the owner set none. */
    getSettings(): Promise<SettingsRow>;
    putSettings(settings: SettingsRow): Promise<void>;

    /** Adds a model, or changes one; a model removed before is added again. */
    putModel(model: ModelRow): Promise<void>;
    /** A model not removed. */
    getModel(name: string): Promise<ModelRow | null>;
    /** By name, those not removed. */
    listModels(): Promise<ModelRow[]>;
    insertModelVersion(version: ModelVersionRow): Promise<void>;
    /** A version not removed. */
    getModelVersion(name: string, version: number): Promise<ModelVersionRow | null>;
    /** A model's versions not removed, newest first; or every model's, when `name` is null. */
    listModelVersions(name: string | null): Promise<ModelVersionRow[]>;
    /** The highest number any version of the model had, removed or not; 0 for none. */
    latestModelVersion(name: string): Promise<number>;
    /** When the version was removed; null when it wasn't, or there is none. */
    modelVersionRemovedAt(name: string, version: number): Promise<number | null>;
    removeModelVersion(name: string, version: number, at: number): Promise<void>;
    /** Removes the model with every version of it not removed yet. */
    removeModel(name: string, at: number): Promise<void>;
    /** How many open jobs run with the model's version, or with any of its versions when `version` is null. */
    countOpenJobsWith(name: string, version: number | null): Promise<number>;
}
