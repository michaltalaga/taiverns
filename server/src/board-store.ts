// A pool's board's storage, behind a small interface (CONTEXT.md, decision 4): the pool's Durable Object keeps it in
// its SQLite storage (sqlite-board-store.ts), and a build on Node and PostgreSQL would implement the same interface.
//
// The board calls the store from one operation at a time. In the Durable Object each operation runs in one turn, so its
// writes land together; a PostgreSQL store would run each board operation in one transaction, one at a time per pool.
// Instants are milliseconds since the epoch.

import type { AttemptOutcome, Json, JobError, JobResult, JobState, Machine, Plugin, Priority, Progress, Requirements, RunRecord, Sha256, WorkerStats } from "@taiverns/shared";

export interface JobRow {
    id: string;
    /** The order jobs were posted in, for first come, first served among equals. Set by the store. */
    seq: number;
    poolId: string;
    accountId: string;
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
    /** How many attempts have started. */
    attempts: number;
    /** The worker holding the job while it is leased or running. */
    workerId: string | null;
    leaseExpiresAt: number | null;
    /** When the attempt in progress times out, if the job has a timeout. */
    deadlineAt: number | null;
    progress: Progress | null;
    result: JobResult | null;
    error: JobError | null;
    createdAt: number;
    updatedAt: number;
    endedAt: number | null;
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
    loadedModel: string | null;
    modelsOnDisk: string[];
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

/** How a worker's attempts at the pool's jobs ended, keyed by the worker's id. */
export interface WorkerStatsRow extends WorkerStats {
    workerId: string;
}

/** A page of the pool's jobs, newest first. */
export interface JobQuery {
    /** Only jobs in these states; null for all. */
    states: readonly JobState[] | null;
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
}

export interface BoardStore {
    /** Stores a new job and returns it with its `seq`. */
    insertJob(job: Omit<JobRow, "seq">): Promise<JobRow>;
    updateJob(job: JobRow): Promise<void>;
    getJob(id: string): Promise<JobRow | null>;
    getJobByIdempotencyKey(accountId: string, idempotencyKey: string): Promise<JobRow | null>;
    /** Queued jobs, in the order they were posted. */
    listQueuedJobs(): Promise<JobRow[]>;
    /** The job leased to or running on a worker, if any. */
    getActiveJob(workerId: string): Promise<JobRow | null>;
    /** Leased or running jobs whose lease or deadline is at or before `now`. */
    listDueJobs(now: number): Promise<JobRow[]>;
    /** The earliest lease expiry or deadline among leased and running jobs. */
    nextDue(): Promise<number | null>;
    /** Leased and running jobs, in the order they were posted. */
    listActiveJobs(): Promise<JobRow[]>;
    listJobs(query: JobQuery): Promise<JobRow[]>;
    /** How many jobs are in each state; a state with none may be missing. */
    countJobs(): Promise<Partial<Record<JobState, number>>>;
    /** How many jobs ended at or after `since`, by their state; a state with none may be missing. */
    countEndedSince(since: number): Promise<Partial<Record<JobState, number>>>;

    insertAttempt(attempt: AttemptRow): Promise<void>;
    updateAttempt(attempt: AttemptRow): Promise<void>;
    deleteAttempt(jobId: string, number: number): Promise<void>;
    getAttempt(jobId: string, number: number): Promise<AttemptRow | null>;
    listAttempts(jobId: string): Promise<AttemptRow[]>;
    /** How each worker's ended attempts ended; a worker with none may be missing. */
    workerStats(): Promise<WorkerStatsRow[]>;

    putWorker(worker: WorkerRow): Promise<void>;
    getWorker(id: string): Promise<WorkerRow | null>;
    /** Workers that are connected, registered and free, longest waiting first. */
    listReadyWorkers(): Promise<WorkerRow[]>;
    /** Every worker that has connected to the pool. */
    listWorkers(): Promise<WorkerRow[]>;

    putFile(file: FileRow): Promise<void>;
    /** Of these hashes, the ones the pool doesn't hold. */
    missingFiles(hashes: readonly Sha256[]): Promise<Sha256[]>;

    insertUpload(upload: UploadRow): Promise<void>;
    getUpload(tokenHash: string): Promise<UploadRow | null>;
    deleteUploadsExpiredBy(now: number): Promise<void>;
}
