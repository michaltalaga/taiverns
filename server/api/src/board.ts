// A pool's board: its jobs, their leases and attempts, the workers serving it, and the files it holds (DESIGN.md,
// "A quest's life"). Each pool has its own. It knows nothing of Cloudflare: it stores through a BoardStore, reads the
// time from a Clock, reaches open connections through Connections, and asks to be woken through an AlarmScheduler.
// The pool's Durable Object (pool-object.ts) supplies them. Who may call it was settled before: the directory
// authorized the key for the pool.

import type { AccountStoreKind, Attempt, AttemptOutcome, BoardView, CancelReason, ClientEvent, Job, JobError, JobEvent, JobFilters, JobPage, JobResult, JobState, JobSummary, Model, ModelVersion, PoolStats, PoolStorage, QueueView, RunRecord, ServerMessage, Sha256, Signal, Todo, Waiting, WorkerActivity, WorkerMessage, WorkerStatus } from "@taiverns/shared";
import { clientAwayDefaultSeconds, queuedShown, recentShown, workerProtocol } from "@taiverns/shared";
import type { Principal } from "./auth";
import type { AttemptRow, BoardStore, JobRow, ModelVersionRow, SettingsRow, StoreAuthorizationRow, StoreConfig, StoreConfigRow, StoreSignIn, UploadRow, WorkerRow, WorkerStatsRow } from "./board-store";
import { dayText } from "./days";
import { BoardError } from "./errors";
import { ModelCatalog, modelsOf, offeredModel, versionView } from "./models";
import { assign, lineOrder, waitingReason } from "./scheduler";
import { newSecret, sha256Hex } from "./secrets";
import { earliest, StorageCleanup, type StoreOpener } from "./storage";
import { storePlace } from "./store-providers";

/** How long the owner has to sign in to an account for the pool's store. */
export const storeAuthorizationMs = 10 * 60 * 1000;
import type { Failure, JobListQuery, NewJob } from "./validate";

export interface Clock {
    /** Milliseconds since the epoch. */
    now(): number;
}

export const systemClock: Clock = { now: () => Date.now() };

/**
 * The board's open connections: each worker's, and each client's (a quest giver's), over which it follows jobs, serving
 * the files of some (`GET /pools/{pool}/events`). A client's connection is known by its own id, since one key may have
 * several, one for each process that posts with it.
 */
export interface Connections {
    isWorkerConnected(workerId: string): boolean;
    /** Sends to the worker's open connection; false when it has none. */
    sendToWorker(workerId: string, message: ServerMessage): boolean;
    /** Closes the key's connections, a worker's or a client's, and returns the jobs the client's served. */
    closeKey(keyId: string, reason: string): string[];
    /** The client's connection follows the job from now, serving its files or not, in place of how it followed it before. */
    follow(connectionId: string, jobId: string, serving: boolean): void;
    /** The connection stops following these jobs; returns those it served. */
    unfollow(connectionId: string, jobIds: readonly string[]): string[];
    /** The connection closed, and follows nothing any more; returns the jobs it served. */
    connectionClosed(connectionId: string): string[];
    /** Whether the connection follows the job serving it. */
    servesOn(connectionId: string, jobId: string): boolean;
    sendToConnection(connectionId: string, event: ClientEvent): void;
    /** Whether an open connection follows the job. */
    isFollowed(jobId: string): boolean;
    sendToFollowers(jobId: string, event: JobEvent): void;
    /** The job ended: no connection follows it any more. */
    endFollowing(jobId: string): void;
    /** Whether an open connection serves the job. */
    isServing(jobId: string): boolean;
    /** Sends to the connections that serve the job; false when there are none. */
    sendToServing(jobId: string, signal: Signal): boolean;
}

export interface AlarmScheduler {
    /** Wakes the board at `at` or before. With `replace`, sets exactly `at`, or clears the alarm when `at` is null; without, only ever brings it earlier. */
    wakeAt(at: number | null, replace: boolean): Promise<void>;
}

export interface BoardSettings {
    leaseMs: number;
}

/** An upload link to make: what UploadRow holds, with how long the link lasts instead of when it expires. */
export type NewUpload = Omit<UploadRow, "tokenHash" | "expiresAt"> & { lifetimeMs: number };

/** A job lost this many times fails, whatever its maxAttempts: it may be what crashes its workers (DESIGN.md, "A quest crashes its peon twice"). */
export const lostAttemptsLimit = 2;

const errors = {
    lost: (): JobError => ({ code: "lost", message: "The lease expired: the worker stopped sending heartbeats.", retryable: true }),
    abandoned: (): JobError => ({ code: "lost", message: "The worker said it was free while it held the job.", retryable: true }),
    timedOut: (seconds: number | null, todos: number): JobError => ({ code: "timedOut", message: todos === 1 ? `The attempt ran past the job's timeout of ${seconds} seconds.` : `The attempt ran past the job's timeout of ${seconds} seconds for each of its ${todos} todos.`, retryable: true }),
    lostTwice: (): JobError => ({ code: "lostTwice", message: `The job was lost ${lostAttemptsLimit} times; it may be what crashes its workers, so it isn't tried again.`, retryable: false }),
    clientAway: (): JobError => ({ code: "clientAway", message: "Its client went away with the only copy of its input files, and didn't come back in the time the job waits for it.", retryable: false }),
    /** Every todo failed: the job fails with the first one's error. */
    everyTodo: (result: JobResult): JobError => {
        const first = result.todos[0]!.error!;
        return result.todos.length === 1 ? first : { code: first.code, message: `All ${result.todos.length} todos failed. The first: ${first.message}`, retryable: false };
    },
};

/** The files a job's worker fetches, each once: every todo's input document and input files. */
export function inputFiles(todos: readonly Todo[]): Sha256[] {
    return [...new Set(todos.flatMap((todo) => (todo.input === null ? todo.files : [todo.input.sha256, ...todo.files])))];
}

/** The files a worker hands back, each once: every todo's output document and output files. */
export function outputFiles(result: JobResult): Sha256[] {
    return [...new Set(result.todos.flatMap((todo) => (todo.output === null ? todo.files : [todo.output.sha256, ...todo.files])))];
}

export class Board {
    /** The pool's models. */
    readonly models: ModelCatalog;
    /** What the pool deletes from its store, and when. */
    readonly storage: StorageCleanup;

    constructor(private readonly store: BoardStore, private readonly clock: Clock, private readonly connections: Connections, private readonly alarm: AlarmScheduler, private readonly settings: BoardSettings, openStore: StoreOpener) {
        this.models = new ModelCatalog(store, clock);
        this.storage = new StorageCleanup(store, clock, alarm, openStore);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Jobs, for quest givers

    /** Posts a job to this pool, or returns the one already posted under the same idempotency key, with whether it is new. */
    async postJob(principal: Principal, poolId: string, request: NewJob): Promise<{ job: Job; created: boolean }> {
        const { accountId, keyId } = principal;
        if (request.idempotencyKey !== null) {
            const existing = await this.store.getJobByIdempotencyKey(accountId, request.idempotencyKey);
            if (existing !== null) return { job: await this.view(existing), created: false };
        }
        const now = this.clock.now();
        const modelVersion = request.model === null ? null : await this.models.resolve(request.model);
        if (modelVersion !== null && !modelVersion.kinds.includes(request.kind)) throw new BoardError("invalid", `The model ${modelVersion.name}, version ${modelVersion.version}, is for ${modelVersion.kinds.join(", ")}, not ${request.kind}.`);
        const resolved = { model: modelVersion?.name ?? null, modelVersion, requirements: { ...modelVersion?.requirements, ...request.requirements } };
        // Its client is there, and comes to serve its files once it has the job's id: the time it may be away starts now, and stops when it comes.
        const clientAwayEndsAt = (await this.onlyClientHas(inputFiles(request.todos))) ? now + (await this.clientAwaySecondsOf(request)) * 1000 : null;
        const job = await this.store.insertJob({ id: crypto.randomUUID(), poolId, accountId, keyId, ...request, ...resolved, clientAwayEndsAt, state: "queued", attempts: 0, workerId: null, lastWorkerId: null, startedAt: null, leaseExpiresAt: null, deadlineAt: null, progress: null, result: null, error: null, createdAt: now, updatedAt: now, endedAt: null });
        await this.store.addJobFiles(job.id, inputFiles(job.todos), "input");
        await this.dispatch();
        if (clientAwayEndsAt !== null) await this.alarm.wakeAt(clientAwayEndsAt, false);
        return { job: await this.view(await this.mustGetJob(job.id)), created: true };
    }

    /** A job the caller may see: its own account's, or any for an admin. */
    async getJob(principal: Principal, jobId: string): Promise<Job> {
        return this.view(await this.visibleJob(principal, jobId));
    }

    /** A client key cancels its own account's jobs, and so does an account key, which sees the others too; an admin cancels any. */
    async cancelJob(principal: Principal, jobId: string): Promise<Job> {
        const job = await this.visibleJob(principal, jobId);
        if (!principal.admin && principal.role === "account" && job.accountId !== principal.accountId) throw new BoardError("forbidden", "An account key cancels only its own account's jobs.");
        if (job.state === "cancelled") return this.view(job);
        if (job.state === "succeeded" || job.state === "failed") throw new BoardError("conflict", `The job already ${job.state}.`);
        if (job.workerId !== null) {
            await this.endAttempt(job, "cancelled", null, null);
            this.connections.sendToWorker(job.workerId, { type: "cancel", jobId: job.id, attempt: job.attempts, reason: "cancelled" });
        }
        return this.view(await this.finish(job, "cancelled", null, null));
    }

    /**
     * Deletes an ended job, with its input and loot (CONTEXT.md, decision 71): its own account's account key deletes it,
     * and so does the pool's owner's, and an admin. From then it is gone from every list, count and view, and its files go
     * from the store at the board's next wake, each once no other job or model version names it. Its row and attempts stay
     * on the board as its record, which no call shows. Returns the job as it was.
     */
    async deleteJob(principal: Principal, jobId: string): Promise<Job> {
        const job = await this.visibleJob(principal, jobId);
        if (!principal.admin && job.accountId !== principal.accountId && principal.ownsPool !== true) throw new BoardError("forbidden", "An account key deletes only its own account's jobs, unless its account owns the pool.");
        if (!isEnded(job.state)) throw new BoardError("conflict", `The job is ${job.state}: cancel it first.`);
        const view = await this.view(job);
        const now = this.clock.now();
        await this.store.deleteJob(job.id, now);
        await this.storage.wakeBy(now);
        return view;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The board at a glance, for the pool's members and admins (the dashboard)

    async boardView(): Promise<BoardView> {
        const now = this.clock.now();
        const workers = await this.store.listWorkers();
        const connected = workers.filter((worker) => this.isConnected(worker));
        const active = await this.store.listActiveJobs();
        const queued = (await this.store.listQueuedJobs()).sort(lineOrder);
        const stats = new Map((await this.store.workerStats()).map((row) => [row.workerId, row]));
        const counts = await this.store.countJobs();
        const lastDay = await this.store.countEndedSince(now - 24 * 60 * 60 * 1000);
        const activeByWorker = new Map(active.map((job) => [job.workerId, job]));
        const versions = await this.models.allVersions();
        const statuses = workers.map((worker) => this.workerStatus(worker, activeByWorker.get(worker.id) ?? null, stats.get(worker.id) ?? null, versions)).sort(byActivity);
        const shown = queued.slice(0, queuedShown);
        const away = await this.waitingForClient(shown);
        return {
            counts: { queued: 0, leased: 0, running: 0, succeeded: 0, failed: 0, cancelled: 0, ...counts },
            lastDay: { succeeded: lastDay.succeeded ?? 0, failed: lastDay.failed ?? 0, cancelled: lastDay.cancelled ?? 0 },
            workers: statuses,
            active: active.map((job) => summary(job, null)),
            queued: shown.map((job, index) => summary(job, waitingFor(connected, away, job, index + 1))),
            recent: (await this.store.listJobs({ states: endedStates, kind: null, model: null, tags: [], workerId: null, accountId: null, beforeSeq: null, limit: recentShown })).map((job) => summary(job, null)),
        };
    }

    /** The pool's ended attempts, tallied by day and alike, from the day `sinceDay` on, or every day for null: what its Stats tab shows (CONTEXT.md, decision 78). */
    async statsView(sinceDay: number | null): Promise<PoolStats> {
        return { tallies: (await this.store.attemptTallies(sinceDay)).map((tally) => ({ ...tally, day: dayText(tally.day) })) };
    }

    /** What the queued jobs need, for the pool's peons: the first in line, each with why it waits, and the model versions they run with. */
    async queueView(): Promise<QueueView> {
        const connected = (await this.store.listWorkers()).filter((worker) => this.isConnected(worker));
        const queued = (await this.store.listQueuedJobs()).sort(lineOrder);
        const shown = queued.slice(0, queuedShown);
        const away = await this.waitingForClient(shown);
        const models = new Map<string, ModelVersion>();
        for (const { modelVersion } of shown) if (modelVersion !== null) models.set(`${modelVersion.name}@${modelVersion.version}`, versionView(modelVersion));
        return {
            count: queued.length,
            jobs: shown.map((job, index) => ({
                id: job.id,
                kind: job.kind,
                model: job.modelVersion === null ? null : { name: job.modelVersion.name, version: job.modelVersion.version },
                requirements: job.requirements,
                priority: job.priority,
                waiting: waitingFor(connected, away, job, index + 1),
                createdAt: instant(job.createdAt),
            })),
            models: [...models.values()],
        };
    }

    /**
     * The jobs the caller may see, newest first, a page at a time: a client key's own account's, so that a quest giver
     * that started again finds what it left; every job of the pool for an account key, whose account belongs to it (the
     * directory checked); any for an admin. Of those, the jobs in `states`, or in any state for null, of `kind` and run
     * with `model` for those given, that carry every one of `tags`, and that `worker` holds, or ran the last attempt of
     * once they ended, for one given. A queued job's place in line is counted among all queued jobs, as `getJob` says it.
     */
    async listJobs(principal: Principal, { states, kind, model, tags, worker, before, limit }: JobListQuery): Promise<JobPage> {
        const accountId = principal.admin || principal.role === "account" ? null : principal.accountId;
        let beforeSeq: number | null = null;
        if (before !== null) {
            const after = await this.store.getJob(before);
            if (after === null || (accountId !== null && after.accountId !== accountId)) throw new BoardError("invalid", `before names no job of the pool that this key sees: ${before}.`);
            beforeSeq = after.seq;
        }
        const jobs = await this.store.listJobs({ states, kind, model, tags, workerId: worker, accountId, beforeSeq, limit: limit + 1 });
        const page = jobs.slice(0, limit);
        const waiting = page.some((job) => job.state === "queued") ? await this.waitingOf() : new Map<string, Waiting>();
        return { jobs: page.map((job) => summary(job, waiting.get(job.id) ?? null)), next: jobs.length > limit ? page[page.length - 1]!.id : null };
    }

    /** The kinds, models and tags of the pool's jobs, to list them by: for its members, who see all its jobs. */
    async jobFilters(): Promise<JobFilters> {
        return this.store.listJobFilters();
    }

    /** Why each queued job waits, and its place in line. */
    private async waitingOf(): Promise<Map<string, Waiting>> {
        const connected = (await this.store.listWorkers()).filter((worker) => this.isConnected(worker));
        const queued = (await this.store.listQueuedJobs()).sort(lineOrder);
        const away = await this.waitingForClient(queued);
        return new Map(queued.map((job, index) => [job.id, waitingFor(connected, away, job, index + 1)]));
    }

    /**
     * The jobs that can't go to a worker yet for want of their client: they have input files the pool's store doesn't
     * hold, which only their client has, and no client serves them to hand them over. A todo's input
     * document is such a file too.
     */
    private async waitingForClient(jobs: readonly JobRow[]): Promise<Set<JobRow>> {
        const away = new Set<JobRow>();
        const hasStore = (await this.store.getStoreConfig()) !== null;
        for (const job of jobs) {
            const files = inputFiles(job.todos);
            if (files.length === 0 || this.connections.isServing(job.id)) continue;
            if (!hasStore || (await this.store.missingFiles(files)).length > 0) away.add(job);
        }
        return away;
    }

    /** Whether only a client can hand over some of these input files: the pool has no store, or its store lacks some. */
    private async onlyClientHas(files: readonly Sha256[]): Promise<boolean> {
        if (files.length === 0) return false;
        return (await this.store.getStoreConfig()) === null || (await this.store.missingFiles(files)).length > 0;
    }

    /** How long a job waits for its client once it has gone: as the job says, or else as the pool's owner set, or else the server's default. */
    private async clientAwaySecondsOf(job: { clientAwaySeconds: number | null }): Promise<number> {
        return job.clientAwaySeconds ?? (await this.store.getSettings()).clientAwaySeconds ?? clientAwayDefaultSeconds;
    }

    /** The job's client is away from now on: unless one comes back within the job's time to wait, the job is cancelled if it is queued then. */
    private async startClientAway(job: JobRow): Promise<void> {
        const endsAt = this.clock.now() + (await this.clientAwaySecondsOf(job)) * 1000;
        await this.store.updateJob({ ...job, clientAwayEndsAt: endsAt });
        await this.alarm.wakeAt(endsAt, false);
    }

    /**
     * Starts the time for the queued jobs that wait for their client with none running: their client went unseen, as when
     * the server started again and dropped its connections, or their files left with the pool's store.
     */
    private async startClientAwayFor(away: ReadonlySet<JobRow>): Promise<void> {
        for (const job of away) if (job.clientAwayEndsAt === null) await this.startClientAway(job);
    }

    private workerStatus(worker: WorkerRow, job: JobRow | null, stats: WorkerStatsRow | null, versions: readonly ModelVersionRow[]): WorkerStatus {
        const models = modelsOf(versions, worker.loadedFiles, worker.filesOnDisk);
        return {
            id: worker.id,
            accountId: worker.accountId,
            activity: this.activity(worker, job),
            version: worker.version,
            plugins: worker.plugins,
            machine: worker.machine,
            loadedModel: models.loaded,
            modelsOnDisk: models.onDisk,
            filesOnDisk: worker.filesOnDisk.length,
            cache: worker.cache,
            job: job === null ? null : summary(job, null),
            readySince: nullableInstant(worker.readySince),
            lastSeenAt: instant(worker.lastSeenAt),
            servesPage: worker.servesPage,
            stats: { succeeded: stats?.succeeded ?? 0, failed: stats?.failed ?? 0, lost: stats?.lost ?? 0, averageMs: stats?.averageMs ?? null },
        };
    }

    /** A job the worker still holds shows it working even while it is away: it may come back to it before the lease runs out. */
    private activity(worker: WorkerRow, job: JobRow | null): WorkerActivity {
        if (job !== null) return "working";
        if (!this.isConnected(worker)) return "offline";
        if (worker.plugins === null) return "connecting";
        return worker.readySince === null ? "busy" : "idle";
    }

    private isConnected(worker: WorkerRow): boolean {
        return worker.connectionId !== null && this.connections.isWorkerConnected(worker.id);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Jobs, for workers. Both reports are idempotent: a worker repeats them until they are accepted.

    /**
     * The attempt ran every todo, and the result has one for each. Output files, and output documents, go to the client
     * directly, or to the pool's store, before the job is reported done: the record says which, and the pool must hold
     * those it says went to the store. The job succeeds when one of its todos did; when none did, it fails.
     */
    async done(workerId: string, jobId: string, attempt: number, result: JobResult, record: RunRecord): Promise<Job> {
        const { job, current } = await this.reportedAttempt(workerId, jobId, attempt);
        // A repeat: the attempt ended with this report, its todos having all failed or not.
        if (current.outcome === "succeeded" || (current.outcome === "failed" && job.result !== null)) return this.view(job);
        if (current.outcome !== null) throw notLeased(job, attempt, current.outcome);
        if (result.todos.length !== job.todos.length) throw new BoardError("invalid", `The job has ${job.todos.length} todos, and the result ${result.todos.length}: it needs one for each, in their order.`);
        const direct = record.transfer?.outputs === "local" || record.transfer?.outputs === "internet";
        const missing = direct ? [] : await this.store.missingFiles(outputFiles(result));
        if (missing.length > 0) throw new BoardError("missingFiles", `Upload these files to the pool's store first, or hand them to the client directly and say so in the record's transfer: ${missing.join(", ")}.`);
        if (result.todos.every((todo) => todo.error !== null)) {
            const error = errors.everyTodo(result);
            await this.endAttempt(job, "failed", error, record);
            return this.view(await this.finish(job, "failed", result, error));
        }
        await this.endAttempt(job, "succeeded", null, record);
        return this.view(await this.finish(job, "succeeded", result, null));
    }

    async failed(workerId: string, jobId: string, failure: Failure): Promise<Job> {
        const { job, current } = await this.reportedAttempt(workerId, jobId, failure.attempt);
        if (current.outcome === "failed") return this.view(job);
        if (current.outcome !== null) throw notLeased(job, failure.attempt, current.outcome);
        if (failure.error.retryable) return this.view(await this.retryOrFail(job, "failed", failure.error, failure.record));
        await this.endAttempt(job, "failed", failure.error, failure.record);
        return this.view(await this.finish(job, "failed", null, failure.error));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Workers' connections

    /** A worker opened a connection. It replaces any other, and starts unregistered and busy until the worker registers and says it is ready. */
    async connectWorker(workerId: string, accountId: string, connectionId: string): Promise<void> {
        const known = await this.store.getWorker(workerId);
        const now = this.clock.now();
        await this.store.putWorker({ id: workerId, accountId, connectionId, version: known?.version ?? null, plugins: null, machine: known?.machine ?? null, loadedFiles: known?.loadedFiles ?? [], filesOnDisk: known?.filesOnDisk ?? [], cache: known?.cache ?? null, downloadsModels: known?.downloadsModels ?? true, servesPage: known?.servesPage ?? false, readySince: null, lastSeenAt: now });
    }

    /** A worker's connection closed. Its job, if it has one, stays leased to it: the worker may reconnect and go on, or the lease expires. */
    async disconnectWorker(workerId: string, connectionId: string): Promise<void> {
        const worker = await this.store.getWorker(workerId);
        if (worker === null || worker.connectionId !== connectionId) return;
        await this.store.putWorker({ ...worker, connectionId: null, readySince: null, lastSeenAt: this.clock.now() });
    }

    async workerMessage(workerId: string, connectionId: string, message: WorkerMessage): Promise<void> {
        const worker = await this.store.getWorker(workerId);
        if (worker === null || worker.connectionId !== connectionId) return;
        if (message.type === "register") return this.register(worker, message);
        if (worker.plugins === null) {
            this.send(worker.id, { type: "error", code: "invalid", message: "Register on this connection first." });
            return;
        }
        switch (message.type) {
            case "ready":
                return this.ready(worker);
            case "heartbeat":
                return this.heartbeat(worker, message);
            case "busy":
                return this.busy(worker);
            case "decline":
                return this.decline(worker, message.jobId, message.attempt);
            case "signal":
                return this.signalFromWorker(worker, message);
        }
    }

    /** A worker's signal goes to the clients serving the job; the worker hears `clientAway` when there are none. */
    private async signalFromWorker(worker: WorkerRow, signal: Signal): Promise<void> {
        const job = await this.store.getJob(signal.jobId);
        if (job === null || job.workerId !== worker.id || job.attempts !== signal.attempt) {
            this.send(worker.id, { type: "error", code: "notLeased", message: `Attempt ${signal.attempt} of job ${signal.jobId} isn't this worker's: its signal went nowhere.` });
            return;
        }
        if (!this.connections.sendToServing(job.id, signal)) this.send(worker.id, { type: "clientAway", jobId: job.id, attempt: signal.attempt });
    }

    /**
     * A client's signal, from a connection that serves the job it names, goes to the worker holding the attempt it names.
     * One from a connection that doesn't serve the job, for another attempt, or for a job no worker holds, is dropped: the
     * worker that sent what it answers has gone.
     */
    async signalFromClient(connectionId: string, signal: Signal): Promise<void> {
        if (!this.connections.servesOn(connectionId, signal.jobId)) return;
        const job = await this.store.getJob(signal.jobId);
        if (job === null || job.workerId === null || job.attempts !== signal.attempt) return;
        this.connections.sendToWorker(job.workerId, signal);
    }

    /**
     * A client's connection follows these jobs, serving their files or not, in place of how it followed them before
     * (CONTEXT.md, decision 18). Each gets its state now, or its end if it ended, which it doesn't follow then; one the
     * client may not see gets an error naming it. Serving a job ends the time its client may be away, and a queued job
     * that waited for its client may then go to a worker.
     */
    async follow(principal: Principal, connectionId: string, jobIds: readonly string[], serving: boolean): Promise<void> {
        const followed: string[] = [];
        for (const jobId of new Set(jobIds)) {
            const job = await this.store.getJob(jobId);
            if (job === null || !sees(principal, job)) {
                this.connections.sendToConnection(connectionId, { type: "error", jobId, code: "notFound", message: `There is no job ${jobId}.` });
                continue;
            }
            if (job.deletedAt !== null) {
                this.connections.sendToConnection(connectionId, { type: "error", jobId, code: "gone", message: gone(job).message });
                continue;
            }
            if (isEnded(job.state)) {
                this.connections.unfollow(connectionId, [jobId]);
                this.connections.sendToConnection(connectionId, { type: "end", job: await this.view(job) });
                continue;
            }
            const servedBefore = this.connections.servesOn(connectionId, jobId);
            this.connections.follow(connectionId, jobId, serving);
            if (serving && job.clientAwayEndsAt !== null) await this.store.updateJob({ ...job, clientAwayEndsAt: null });
            if (!serving && servedBefore) await this.clientGone(jobId);
            followed.push(jobId);
        }
        // Each state is read once all are followed, so that a job whose client came to serve it no longer says it waits for it.
        const jobs = (await Promise.all(followed.map((jobId) => this.mustGetJob(jobId)))).filter((job) => !isEnded(job.state));
        const waiting = jobs.some((job) => job.state === "queued") ? await this.waitingOf() : new Map<string, Waiting>();
        for (const job of jobs) this.connections.sendToConnection(connectionId, { type: "state", job: await this.view(job, waiting) });
        // After the states, so that an offer's `leased` comes after the `queued` it follows.
        if (serving && jobs.some((job) => job.state === "queued")) await this.dispatch();
    }

    /** A client's connection stops following these jobs. For each it served, that client is away from now on. */
    async unfollow(connectionId: string, jobIds: readonly string[]): Promise<void> {
        for (const jobId of this.connections.unfollow(connectionId, jobIds)) await this.clientGone(jobId);
    }

    /** A client's connection closed. For each job it served, that client is away from now on. */
    async connectionClosed(connectionId: string): Promise<void> {
        for (const jobId of this.connections.connectionClosed(connectionId)) await this.clientGone(jobId);
    }

    /**
     * The last client serving the job has gone. The time it may be away starts, for a job whose files only it has: queued
     * when it runs out, the job is cancelled. The worker holding the job hears `clientAway`, so that it stops waiting for an answer.
     */
    private async clientGone(jobId: string): Promise<void> {
        if (this.connections.isServing(jobId)) return;
        const job = await this.store.getJob(jobId);
        if (job === null || isEnded(job.state)) return;
        if (await this.onlyClientHas(inputFiles(job.todos))) await this.startClientAway(job);
        if (job.workerId !== null && (job.state === "leased" || job.state === "running")) this.send(job.workerId, { type: "clientAway", jobId, attempt: job.attempts });
    }

    /**
     * Closes the connections of these keys, workers' and clients', when they were revoked or their account left the pool. A
     * worker's job goes back on the board at once, with the attempt undone rather than counted, and the worker hears it
     * should stop it (`left`): the job waits for no lease to run out, and counts no attempt the worker lost through no
     * fault of the job's (CONTEXT.md, decision 60). A client whose connection closes this way is away from the jobs it
     * served, as when it goes by itself.
     */
    async closeConnections(keyIds: readonly string[], reason: string): Promise<void> {
        const held: JobRow[] = [];
        for (const keyId of keyIds) {
            const job = await this.store.getActiveJob(keyId);
            if (job !== null) {
                this.send(keyId, { type: "cancel", jobId: job.id, attempt: job.attempts, reason: "left" });
                held.push(job);
            }
            for (const jobId of this.connections.closeKey(keyId, reason)) await this.clientGone(jobId);
        }
        // Once the workers' connections are closed, so that none of them is offered its job again.
        for (const job of held) await this.undoAttempt(job);
        if (held.length > 0) await this.dispatch();
    }

    /**
     * The pools a worker's key has joined changed (CONTEXT.md, decision 60): its connection here hears the whole list, and
     * it connects to the pools it doesn't yet. Where it no longer serves this pool, its connection is closed, its job here
     * going back on the board, as for a revoked key.
     */
    async workerPools(workerId: string, pools: string[], serves: boolean): Promise<void> {
        this.send(workerId, { type: "pools", pools });
        if (!serves) await this.closeConnections([workerId], "The peon's key left the pool.");
    }

    /** What a worker whose key was revoked ran here goes to another worker's name, its quests and its stats, and the board forgets it (CONTEXT.md, decision 83). */
    async moveRuns(from: string, to: string): Promise<void> {
        await this.store.moveRuns(from, to);
    }

    private async register(worker: WorkerRow, message: Extract<WorkerMessage, { type: "register" }>): Promise<void> {
        // A worker that speaks another version of the protocol would fail every job it took: it stays unregistered, and is offered none.
        if (message.protocol !== workerProtocol) {
            const older = (message.protocol ?? 1) < workerProtocol;
            this.send(worker.id, { type: "error", code: "invalid", message: older ? `This peon is older than the server, which needs protocol ${workerProtocol} (jobs with todos): update it.` : `This peon is newer than the server, which speaks protocol ${workerProtocol}.` });
            return;
        }
        await this.store.putWorker({ ...worker, version: message.workerVersion, plugins: message.plugins, machine: message.machine, loadedFiles: message.loadedFiles, filesOnDisk: message.filesOnDisk, cache: message.cache, downloadsModels: message.downloadsModels ?? true, servesPage: message.servesPage ?? false, lastSeenAt: this.clock.now() });
        // No offer here: the worker answers `registered` with `ready`, `busy` or a heartbeat, which says whether it is free.
        // An offer made now would cross its `ready`, which takes any job it holds as lost, as when it registers again with
        // a model just fetched ahead and the job waiting for it.
        this.send(worker.id, { type: "registered", workerId: worker.id, leaseSeconds: this.settings.leaseMs / 1000 });
    }

    private async ready(worker: WorkerRow): Promise<void> {
        const held = await this.store.getActiveJob(worker.id);
        if (held !== null) await this.retryOrFail(held, "lost", errors.abandoned(), null);
        const now = this.clock.now();
        await this.store.putWorker({ ...worker, readySince: worker.readySince ?? now, lastSeenAt: now });
        const offered = await this.dispatch();
        if (!offered.has(worker.id)) this.send(worker.id, { type: "waiting" });
    }

    /** The worker took a job in another pool: no offers here until it says ready. */
    private async busy(worker: WorkerRow): Promise<void> {
        await this.store.putWorker({ ...worker, readySince: null, lastSeenAt: this.clock.now() });
        this.send(worker.id, { type: "busyAck" });
    }

    /** The worker turns down an offer that crossed its taking a job in another pool. The job goes back at once, with the attempt undone rather than counted. */
    private async decline(worker: WorkerRow, jobId: string, attempt: number): Promise<void> {
        await this.store.putWorker({ ...worker, readySince: null, lastSeenAt: this.clock.now() });
        const job = await this.store.getJob(jobId);
        if (job !== null && job.workerId === worker.id && job.attempts === attempt) await this.undoAttempt(job);
        this.send(worker.id, { type: "declineAck" });
        await this.dispatch();
    }

    /** Puts a job back on the board as it was before its attempt in progress, which is undone rather than counted. */
    private async undoAttempt(job: JobRow): Promise<void> {
        await this.store.deleteAttempt(job.id, job.attempts);
        const previous = await this.store.getAttempt(job.id, job.attempts - 1);
        const queued: JobRow = { ...job, state: "queued", attempts: job.attempts - 1, workerId: null, lastWorkerId: previous?.workerId ?? null, startedAt: null, leaseExpiresAt: null, deadlineAt: null, progress: null, updatedAt: this.clock.now() };
        await this.store.updateJob(queued);
        await this.notify(queued);
        if (queued.clientAwayEndsAt !== null) await this.alarm.wakeAt(queued.clientAwayEndsAt, false);
    }

    private async heartbeat(worker: WorkerRow, message: Extract<WorkerMessage, { type: "heartbeat" }>): Promise<void> {
        const now = this.clock.now();
        const machine = worker.machine === null ? null : { ...worker.machine, ramFreeGb: message.freeMemory.ramGb, gpus: worker.machine.gpus.map((gpu, index) => ({ ...gpu, vramFreeGb: message.freeMemory.vramGb[index] === undefined ? gpu.vramFreeGb : message.freeMemory.vramGb[index] })) };
        await this.store.putWorker({ ...worker, machine, loadedFiles: message.loadedFiles, lastSeenAt: now });
        if (message.job === null) {
            this.send(worker.id, { type: "heartbeatAck", lease: null });
            return;
        }
        const { id, attempt, progress } = message.job;
        const job = await this.store.getJob(id);
        if (job === null || job.workerId !== worker.id || job.attempts !== attempt) {
            const ended = job === null ? null : await this.store.getAttempt(job.id, attempt);
            this.send(worker.id, { type: "cancel", jobId: id, attempt, reason: cancelReason(ended?.outcome ?? null) });
            this.send(worker.id, { type: "heartbeatAck", lease: null });
            return;
        }
        const renewed: JobRow = { ...job, state: "running", leaseExpiresAt: now + this.settings.leaseMs, progress: progress ?? job.progress, updatedAt: now };
        await this.store.updateJob(renewed);
        if (job.state !== "running") await this.notify(renewed);
        if (progress !== null) this.connections.sendToFollowers(job.id, { type: "progress", jobId: job.id, attempt, progress });
        this.send(worker.id, { type: "heartbeatAck", lease: { jobId: job.id, attempt, expiresAt: instant(renewed.leaseExpiresAt!) } });
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Time: the alarm expires leases and attempts that ran past their timeout, ends the queued jobs whose client was away
    // too long with the only copy of their files, and deletes from the pool's store the files nothing names any more.

    async expire(): Promise<void> {
        const now = this.clock.now();
        for (const job of await this.store.listDueJobs(now)) {
            const timedOut = job.deadlineAt !== null && job.deadlineAt <= now;
            if (job.workerId !== null) this.connections.sendToWorker(job.workerId, { type: "cancel", jobId: job.id, attempt: job.attempts, reason: timedOut ? "timedOut" : "lost" });
            await this.retryOrFail(job, timedOut ? "timedOut" : "lost", timedOut ? errors.timedOut(job.timeoutSeconds, job.todos.length) : errors.lost(), null);
        }
        for (const job of await this.store.listClientAwayEnded(now)) {
            // One that no longer waits for its client, its files now in the pool's store, has nothing to end.
            if ((await this.waitingForClient([job])).has(job)) await this.finish(job, "cancelled", null, errors.clientAway());
            else await this.store.updateJob({ ...job, clientAwayEndsAt: null });
        }
        await this.dispatch();
        try {
            await this.storage.sweepIfDue();
        } finally {
            await this.alarm.wakeAt(earliest(await this.store.nextDue(), await this.storage.nextSweep()), true);
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The pool's store, files the pool holds, and upload links, which the Cloudflare Worker checks before it takes bytes

    /** The store the pool's owner connected, with access good for a while yet; null while it has none, and holds no files. */
    async storeConfig(): Promise<StoreConfigRow | null> {
        return this.storage.freshConfig();
    }

    /** The store the pool's owner connected, as it is, for them to see: even one whose provider refuses to renew the access. */
    async connectedStore(): Promise<StoreConfigRow | null> {
        return this.store.getStoreConfig();
    }

    /** Connects the store, in place of any before, and returns it with whether the pool had none. The caller checked it works. */
    async connectStore(config: StoreConfig): Promise<{ store: StoreConfigRow; created: boolean }> {
        const old = await this.store.getStoreConfig();
        const store: StoreConfigRow = { ...config, connectedAt: this.clock.now() };
        await this.store.putStoreConfig(store);
        if (old !== null && storePlace(old) !== storePlace(store)) await this.storage.storeLeft(old);
        // The board wakes to mark the new store as its own, and waits a day from then before it deletes.
        await this.storage.wakeBy(this.clock.now());
        return { store, created: old === null };
    }

    /** Begins the owner's sign-in to an account of `kind`, for ten minutes: returns the state the provider sends back, which names the pool. */
    async beginStoreAuthorization(poolId: string, kind: AccountStoreKind, redirectUri: string): Promise<{ state: string; expiresAt: number }> {
        const state = `${poolId}.${newSecret("signin_")}`;
        const expiresAt = this.clock.now() + storeAuthorizationMs;
        await this.store.insertStoreAuthorization({ stateHash: await sha256Hex(state), kind, redirectUri, expiresAt, outcome: null });
        return { state, expiresAt };
    }

    /** The sign-in the state the provider sent back is for, with how it ended if it did; null when it is unknown or expired. */
    async storeAuthorization(state: string): Promise<StoreAuthorizationRow | null> {
        return this.store.getStoreAuthorization(await sha256Hex(state), this.clock.now());
    }

    /** The sign-in ended so: a browser that comes back with its state again is told the same. */
    async endStoreAuthorization(state: string, outcome: StoreSignIn): Promise<void> {
        await this.store.endStoreAuthorization(await sha256Hex(state), outcome);
    }

    /** The pool's settings, a null where the owner set none. */
    async poolSettings(): Promise<SettingsRow> {
        return this.store.getSettings();
    }

    /**
     * Changes the settings given, and keeps the rest. A job whose client is already away keeps the time it was given; a
     * new time to keep files applies to the jobs already ended too, as a bucket's lifecycle rule does.
     */
    async updatePoolSettings(change: Partial<SettingsRow>): Promise<SettingsRow> {
        const settings = { ...(await this.store.getSettings()), ...change };
        await this.store.putSettings(settings);
        if (change.keepInputsSeconds !== undefined || change.keepOutputsSeconds !== undefined || change.keepModelFilesSeconds !== undefined) await this.storage.wakeBy(this.clock.now());
        return settings;
    }

    /** What the pool's store holds, what the pool will delete from it and what it deleted, for its owner. */
    async storageView(): Promise<PoolStorage> {
        return this.storage.view();
    }

    /** Disconnects the pool's store, and returns what it was; null when none was connected. */
    async disconnectStore(): Promise<StoreConfigRow | null> {
        const store = await this.store.getStoreConfig();
        if (store !== null) await this.store.deleteStoreConfig();
        await this.startClientAwayFor(await this.waitingForClient(await this.store.listQueuedJobs()));
        if (store !== null) await this.storage.storeLeft(store);
        return store;
    }

    /**
     * Whether the file was uploaded to the pool. One its store lacks, as after its owner connected another, or none, is
     * found missing when read. Asked while the file's bytes are being deleted, it answers once they are gone, so that an
     * upload it leads to puts them back after.
     */
    async holdsFile(sha256: Sha256): Promise<boolean> {
        await this.storage.settled(sha256);
        return (await this.store.missingFiles([sha256])).length === 0;
    }

    /** The bytes were uploaded to this pool, and the store checked them. Nothing names them yet: they go in a day unless something does. */
    async addFile(sha256: Sha256, size: number): Promise<void> {
        const now = this.clock.now();
        await this.store.putFile({ sha256, size, addedAt: now });
        await this.storage.wakeBy(now + (await this.storage.times()).unusedSeconds * 1000);
    }

    /** A link to upload a file to the pool, for `lifetimeMs`. Its token goes in the link, and only its hash is stored. An upload in parts not completed by then is aborted. */
    async createUpload(upload: NewUpload): Promise<{ token: string; expiresAt: number }> {
        const now = this.clock.now();
        await this.store.deleteUploadsExpiredBy(now, true);
        const token = newSecret("upload_");
        const expiresAt = now + upload.lifetimeMs;
        await this.store.insertUpload({ tokenHash: await sha256Hex(token), sha256: upload.sha256, size: upload.size, accountId: upload.accountId, expiresAt, method: upload.method, objectKey: upload.objectKey, multipartId: upload.multipartId, partBytes: upload.partBytes });
        if (upload.multipartId !== null) await this.storage.wakeBy(expiresAt);
        return { token, expiresAt };
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Removing model versions: the owner's (CONTEXT.md, decision 61). Their files go once the pool's time to keep them has
    // passed, unless something else names them.

    async removeModelVersion(name: string, version: number): Promise<ModelVersion> {
        const removed = await this.models.removeVersion(name, version);
        await this.storage.wakeBy(this.clock.now() + (await this.storage.times()).modelFilesSeconds * 1000);
        return removed;
    }

    async removeModel(name: string): Promise<Model> {
        const removed = await this.models.remove(name);
        await this.storage.wakeBy(this.clock.now() + (await this.storage.times()).modelFilesSeconds * 1000);
        return removed;
    }

    /** The upload a token allows, if it is for this file and hasn't expired. A token may be used again until then, so that a broken upload can be repeated. */
    async checkUpload(token: string, sha256: Sha256): Promise<UploadRow | null> {
        const upload = await this.store.getUpload(await sha256Hex(token));
        if (upload === null || upload.sha256 !== sha256 || upload.expiresAt <= this.clock.now()) return null;
        return upload;
    }

    /** The upload is complete: its link is spent. */
    async finishUpload(token: string): Promise<void> {
        await this.store.deleteUpload(await sha256Hex(token));
    }

    // -----------------------------------------------------------------------------------------------------------------

    /** Offers queued jobs to free workers (scheduler.ts says which to which), and returns the workers offered one. */
    private async dispatch(): Promise<Set<string>> {
        const workers = (await this.store.listReadyWorkers()).filter((worker) => this.connections.isWorkerConnected(worker.id));
        if (workers.length === 0) return new Set();
        const queued = await this.store.listQueuedJobs();
        const away = await this.waitingForClient(queued);
        await this.startClientAwayFor(away);
        const offers = assign(workers, queued.filter((job) => !away.has(job)));
        for (const { worker, job } of offers) await this.lease(job, worker);
        if (offers.length > 0) await this.alarm.wakeAt(await this.store.nextDue(), false);
        return new Set(offers.map((offer) => offer.worker.id));
    }

    private async lease(job: JobRow, worker: WorkerRow): Promise<void> {
        const now = this.clock.now();
        const attempt = job.attempts + 1;
        // The timeout is each todo's: the attempt has it for every one.
        const deadlineAt = job.timeoutSeconds === null ? null : now + job.timeoutSeconds * 1000 * job.todos.length;
        const leased: JobRow = { ...job, state: "leased", attempts: attempt, workerId: worker.id, lastWorkerId: worker.id, startedAt: now, leaseExpiresAt: now + this.settings.leaseMs, deadlineAt, progress: null, updatedAt: now };
        await this.store.updateJob(leased);
        await this.store.insertAttempt({ jobId: job.id, number: attempt, workerId: worker.id, leasedAt: now, endedAt: null, outcome: null, error: null, record: null });
        await this.store.putWorker({ ...worker, readySince: null });
        this.send(worker.id, {
            type: "offer",
            job: { id: job.id, kind: job.kind, todos: job.todos, model: job.modelVersion === null ? null : offeredModel(job.modelVersion), requirements: job.requirements, attempt, leaseExpiresAt: instant(leased.leaseExpiresAt!), deadlineAt: leased.deadlineAt === null ? null : instant(leased.deadlineAt) },
        });
        await this.notify(leased);
    }

    /** Ends the attempt in progress, which didn't succeed but may on another try. The job goes back on the board, unless it has had all its attempts or was lost too often. */
    private async retryOrFail(job: JobRow, outcome: Extract<AttemptOutcome, "failed" | "lost" | "timedOut">, error: JobError, record: RunRecord | null): Promise<JobRow> {
        await this.endAttempt(job, outcome, error, record);
        if (job.attempts >= job.maxAttempts) return this.finish(job, "failed", null, error);
        const lost = (await this.store.listAttempts(job.id)).filter((attempt) => attempt.outcome === "lost").length;
        if (lost >= lostAttemptsLimit) return this.finish(job, "failed", null, errors.lostTwice());
        const queued: JobRow = { ...job, state: "queued", workerId: null, startedAt: null, leaseExpiresAt: null, deadlineAt: null, progress: null, updatedAt: this.clock.now() };
        await this.store.updateJob(queued);
        await this.notify(queued);
        await this.dispatch();
        // Its client may have gone while it ran: the time left, if any, runs on here.
        if (queued.clientAwayEndsAt !== null) await this.alarm.wakeAt(queued.clientAwayEndsAt, false);
        return (await this.store.getJob(job.id)) ?? queued;
    }

    private async endAttempt(job: JobRow, outcome: AttemptOutcome, error: JobError | null, record: RunRecord | null): Promise<void> {
        const attempt = await this.store.getAttempt(job.id, job.attempts);
        if (attempt === null || attempt.endedAt !== null) return;
        await this.store.updateAttempt({ ...attempt, endedAt: this.clock.now(), outcome, error, record });
    }

    private async finish(job: JobRow, state: "succeeded" | "failed" | "cancelled", result: JobResult | null, error: JobError | null): Promise<JobRow> {
        const now = this.clock.now();
        const ended: JobRow = { ...job, state, workerId: null, leaseExpiresAt: null, deadlineAt: null, result, error, updatedAt: now, endedAt: now };
        await this.store.updateJob(ended);
        if (result !== null) await this.store.addJobFiles(job.id, outputFiles(result), "output");
        const times = await this.storage.times();
        await this.storage.wakeBy(now + Math.min(times.inputsSeconds, times.outputsSeconds) * 1000);
        await this.notify(ended);
        return ended;
    }

    /** Tells the quest givers following a job of its new state; after its end, they no longer follow it, and their connections stay open for their other jobs. */
    private async notify(job: JobRow): Promise<void> {
        const ended = isEnded(job.state);
        if (this.connections.isFollowed(job.id)) this.connections.sendToFollowers(job.id, { type: ended ? "end" : "state", job: await this.view(job) });
        if (ended) this.connections.endFollowing(job.id);
    }

    /** The attempt a worker reports on, which must be one it was given. */
    private async reportedAttempt(workerId: string, jobId: string, attempt: number): Promise<{ job: JobRow; current: AttemptRow }> {
        const job = await this.store.getJob(jobId);
        if (job === null) throw new BoardError("notFound", `There is no job ${jobId}.`);
        const current = await this.store.getAttempt(jobId, attempt);
        if (current === null || current.workerId !== workerId) throw new BoardError("notLeased", `Attempt ${attempt} of job ${jobId} isn't this worker's.`);
        return { job, current };
    }

    /** A job the caller may see (`sees`); one deleted is gone. */
    private async visibleJob(principal: Principal, jobId: string): Promise<JobRow> {
        const job = await this.store.getJob(jobId);
        if (job === null || !sees(principal, job)) throw new BoardError("notFound", `There is no job ${jobId}.`);
        if (job.deletedAt !== null) throw gone(job);
        return job;
    }

    private async mustGetJob(jobId: string): Promise<JobRow> {
        const job = await this.store.getJob(jobId);
        if (job === null) throw new Error(`The job ${jobId} is gone.`);
        return job;
    }

    private send(workerId: string, message: ServerMessage): void {
        this.connections.sendToWorker(workerId, message);
    }

    /** The job as its callers see it; `waiting`, why each queued job waits, when the caller has it already. */
    private async view(job: JobRow, waitingOf?: ReadonlyMap<string, Waiting>): Promise<Job> {
        const attempts = await this.store.listAttempts(job.id);
        const waiting = job.state === "queued" ? ((waitingOf ?? (await this.waitingOf())).get(job.id) ?? null) : null;
        const keptUntil = await this.storage.keptUntil(job);
        return {
            id: job.id,
            pool: job.poolId,
            accountId: job.accountId,
            keyId: job.keyId,
            kind: job.kind,
            todos: job.todos,
            model: job.model,
            modelVersion: job.modelVersion?.version ?? null,
            requirements: job.requirements,
            priority: job.priority,
            timeoutSeconds: job.timeoutSeconds,
            maxAttempts: job.maxAttempts,
            idempotencyKey: job.idempotencyKey,
            tags: job.tags,
            clientAwaySeconds: job.clientAwaySeconds,
            state: job.state,
            worker: job.workerId,
            leaseExpiresAt: nullableInstant(job.leaseExpiresAt),
            progress: job.progress,
            result: job.result,
            error: job.error,
            waiting,
            attempts: attempts.map(attemptView),
            createdAt: instant(job.createdAt),
            updatedAt: instant(job.updatedAt),
            startedAt: nullableInstant(job.startedAt),
            endedAt: nullableInstant(job.endedAt),
            keptUntil: keptUntil === null ? null : { inputs: instant(keptUntil.inputs), outputs: instant(keptUntil.outputs) },
        };
    }
}

/** A client key sees its own account's jobs; an account key, every job of the pool, which its account belongs to (the directory checked); an admin, any. */
function sees(principal: Principal, job: JobRow): boolean {
    return principal.admin || principal.role === "account" || job.accountId === principal.accountId;
}

/** Why a queued job waits, at its place in line: for its client, until when, or for a worker that can run it. */
function waitingFor(connected: readonly WorkerRow[], away: ReadonlySet<JobRow>, job: JobRow, position: number): Waiting {
    if (away.has(job)) return { reason: "clientAway", position, until: nullableInstant(job.clientAwayEndsAt) };
    return { reason: waitingReason(connected, job), position };
}

function gone(job: JobRow): BoardError {
    return new BoardError("gone", `The job ${job.id} was deleted at ${instant(job.deletedAt!)}, with its input and loot.`);
}

function notLeased(job: JobRow, attempt: number, outcome: AttemptOutcome): BoardError {
    return new BoardError("notLeased", `Attempt ${attempt} of job ${job.id} already ended: ${outcome}.`);
}

function cancelReason(outcome: AttemptOutcome | null): CancelReason {
    if (outcome === "cancelled") return "cancelled";
    if (outcome === "timedOut") return "timedOut";
    return "lost";
}

const endedStates: readonly JobState[] = ["succeeded", "failed", "cancelled"];

const activityOrder: readonly WorkerActivity[] = ["working", "idle", "busy", "connecting", "offline"];

/** Working, idle, busy, connecting, then offline; within each, the most recently seen first. */
function byActivity(a: WorkerStatus, b: WorkerStatus): number {
    return activityOrder.indexOf(a.activity) - activityOrder.indexOf(b.activity) || b.lastSeenAt.localeCompare(a.lastSeenAt) || a.id.localeCompare(b.id);
}

function summary(job: JobRow, waiting: Waiting | null): JobSummary {
    return {
        id: job.id,
        accountId: job.accountId,
        keyId: job.keyId,
        kind: job.kind,
        model: job.model,
        modelVersion: job.modelVersion?.version ?? null,
        requirements: job.requirements,
        priority: job.priority,
        tags: job.tags,
        todoCount: job.todos.length,
        state: job.state,
        worker: job.workerId,
        lastWorker: job.lastWorkerId,
        attemptCount: job.attempts,
        maxAttempts: job.maxAttempts,
        progress: job.progress,
        error: job.error,
        waiting,
        createdAt: instant(job.createdAt),
        updatedAt: instant(job.updatedAt),
        startedAt: nullableInstant(job.startedAt),
        endedAt: nullableInstant(job.endedAt),
    };
}

function isEnded(state: Job["state"]): boolean {
    return state === "succeeded" || state === "failed" || state === "cancelled";
}

function instant(milliseconds: number): string {
    return new Date(milliseconds).toISOString();
}

function nullableInstant(milliseconds: number | null): string | null {
    return milliseconds === null ? null : instant(milliseconds);
}

function attemptView(attempt: AttemptRow): Attempt {
    return { number: attempt.number, worker: attempt.workerId, leasedAt: instant(attempt.leasedAt), endedAt: nullableInstant(attempt.endedAt), outcome: attempt.outcome, error: attempt.error, record: attempt.record };
}
