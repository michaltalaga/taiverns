// A quest giver: posts jobs to one pool (a tAIvern) with a client key of that pool, follows them, and collects their
// results. The core is untyped, a kind and its JSON; a kind's package of contracts puts typed jobs on top. It mirrors
// Taiverns.Client, the .NET client (DESIGN.md, "The clients").

import { stat } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { type AddModelVersionRequest, type ClientEvent, connectionStringVariable, type Job, type JobEvent, type JobPage, type JobState, type JobSummary, jobPageLimit, type Json, type JsonFile, type Model, type ModelVersion, type OutputDocument, type PostJobRequest, type Priority, type Progress, parseConnectionString, type Requirements, type Sha256, type SetCurrentVersionRequest, type Todo } from "@taiverns/shared";
import { Api, type CallOptions, JobFailedError, type WebSocketConstructor } from "./api";
import { copyFile, type DownloadRequest, downloadFile, fetchFile, type FileInput, nameOf, openFile, readFile, sha256Of, uploadFile } from "./files";
import { Following } from "./following";
import { HuggingFace } from "./hugging-face";
import { serveJob } from "./serving";
import { StoreCopies } from "./store-copies";
import { defaultDirectOptions } from "./transfer";
import type { TodoFailure, TodoOutput } from "./wire";

export interface TaivernsClientOptions {
    /** The fetch to call the server with; the global one by default. */
    fetch?: typeof globalThis.fetch;
    /** The WebSocket to follow jobs with; the global one by default, which Node has from version 22. Another must take headers and send text, as `new WebSocket(url, { headers })`. */
    WebSocket?: WebSocketConstructor;
    /** Where the loot of this client's jobs arrives when it comes directly from the worker, by sha256: by default a folder in the system's temporary folder. `download` and `readFile` look there first. */
    lootFolder?: string;
}

/** How a job is to be run. Left out, each takes the server's default: no model, no requirements, batch priority, no timeout, three attempts, the tAIvern's time for a client away. */
export interface JobOptions {
    /** A model of the pool, by name ("my-image-model"), or one of its versions ("my-image-model@2"). */
    model?: string;
    /** What the worker's machine must have, over the model version's own requirements. */
    requirements?: Requirements;
    priority?: Priority;
    /** How long each todo may run: an attempt may run this long for each of the job's todos, from its offer. */
    timeoutSeconds?: number;
    /** How many attempts in all before the job fails. */
    maxAttempts?: number;
    /** Posting again with the same key returns the job already posted. */
    idempotencyKey?: string;
    /**
     * Words to find the job by later, such as the project, task or session it is for, where one key posts for several:
     * `list({ tags })` gives the jobs that carry every tag asked for. At most `maxTags`, each of 1 to `maxTagLength`
     * characters with no control characters, matched as written.
     */
    tags?: string[];
    /**
     * How long the job waits for this client once it has gone, while only this client has the job's input files (the pool
     * has no store, or the client went before its files reached it): the job is then cancelled, with the reason
     * `clientAway`, rather than wait for ever. From a minute to a week. Left out, the tAIvern's own setting, or else an hour.
     */
    clientAwaySeconds?: number;
}

export interface PostOptions extends JobOptions, CallOptions {
    /** Input files. They go to the worker directly, and to the pool's store when it has one; the client keeps them until the job ends. */
    files?: FileInput[];
}

/** One todo of a job to post: the kind's own input, and its input files, which go to the worker directly, and to the pool's store when it has one. */
export interface NewTodo {
    input?: unknown;
    files?: FileInput[];
}

/** One todo of a job to post whose input files the pool's store already holds: the kind's own input, and its files, by sha256 (`upload`). */
export interface UploadedTodo {
    input?: unknown;
    files?: Sha256[];
}

/** A version to add to a model: what runs it, for which kinds, and the rest. A file with no url must be in the pool's store. */
export type NewModelVersion = AddModelVersionRequest;

/** A file of this machine for a model version, with its path in the version's folder on a peon ("onnx/model.onnx") when it isn't to be its own name. */
export interface LocalModelFile {
    file: FileInput;
    path?: string;
}

function isLocalModelFile(given: FileInput | LocalModelFile): given is LocalModelFile {
    return typeof given === "object" && !(given instanceof URL) && !(given instanceof Blob) && !(given instanceof Uint8Array) && "file" in given;
}

export function hasEnded(job: Pick<Job, "state">): boolean {
    return job.state === "succeeded" || job.state === "failed" || job.state === "cancelled";
}

/** The states a job can be in while it is still open: those it ends from. Queued, leased and running: the jobs a quest giver that started again may still follow or cancel. */
export const openStates: readonly JobState[] = ["queued", "leased", "running"];

/** The connection string in the environment, which a client given none connects with. */
function fromEnvironment(): string {
    const text = process.env[connectionStringVariable];
    if (text === undefined || text === "") throw new Error(`Set ${connectionStringVariable} to the tAIvern's connection string, which the dashboard gives when it makes a quest giver key, or give the client one.`);
    return text;
}

/**
 * A quest giver. A job's files go directly between it and the worker that runs the job (DESIGN.md, "Files"): the client
 * keeps a job's input files and follows the job until it ends; `close` stops it. The loot arrives in `lootFolder`. When
 * the pool's owner connected a store, the client also copies each job's input files there as soon as it posts the job:
 * once they are there, the job needs nothing more of the client, which may go, and its loot waits in the store. With no
 * store, keep the client, and the files, until the job ends. The client follows all its jobs over one WebSocket, open
 * while it follows any (CONTEXT.md, decision 18).
 */
export class TaivernsClient {
    private readonly api: Api;
    private readonly following: Following;
    private readonly stopping = new AbortController();
    private readonly copies: StoreCopies;

    /** Where the loot of this client's jobs arrives when it comes directly from the worker, by sha256. */
    readonly lootFolder: string;

    /**
     * @param connectionString The tAIvern to post to, and the key to post with, as the dashboard gives them when it makes
     * a quest giver key: `https://<key>@taiverns.example/pools/<pool>`. Left out, it is read from the environment
     * variable `TAIVERNS_URL` (`connectionStringVariable`).
     */
    constructor(connectionString?: string, options?: TaivernsClientOptions);
    /**
     * @param server The server's address, such as "https://taiverns.example".
     * @param pool The pool (the tAIvern) to post to, by id.
     * @param key A client key of that pool: a quest giver's.
     */
    constructor(server: string | URL, pool: string, key: string, options?: TaivernsClientOptions);
    constructor(first?: string | URL, second?: string | TaivernsClientOptions, third?: string, fourth?: TaivernsClientOptions) {
        let server: string | URL, pool: string, key: string, options: TaivernsClientOptions;
        if (typeof second === "string") [server, pool, key, options] = [first!, second, third!, fourth ?? {}];
        else {
            ({ server, pool, key } = parseConnectionString(first === undefined ? fromEnvironment() : String(first)));
            options = second ?? {};
        }
        this.api = new Api(new URL(server), pool, key, options.fetch ?? globalThis.fetch.bind(globalThis), options.WebSocket);
        this.following = new Following(this.api);
        this.copies = new StoreCopies(this.api, this.stopping.signal);
        this.lootFolder = options.lootFolder ?? join(tmpdir(), "taiverns", "loot");
    }

    get server(): URL {
        return this.api.server;
    }

    get pool(): string {
        return this.api.pool;
    }

    /**
     * Posts a job of one todo: the kind with its input, the kind's own JSON, and its input files. The input goes to the
     * worker as a JSON document, directly like the files, and the server keeps only its hash (CONTEXT.md, decision 55).
     */
    post(kind: string, input?: unknown, options: PostOptions = {}): Promise<PostedJob> {
        return this.postTodos(kind, [{ input, files: options.files }], options);
    }

    /**
     * Posts a job of several todos, all of the kind and run with one model version: one worker takes them all, and the
     * result has one for each (`PostedJob.results`). A job has at most `maxTodos` todos, with `maxJobFiles` input files
     * across them: post more as other jobs. Each todo's input goes to the worker as a JSON document, as its files do:
     * directly, and to the pool's store when it has one. The client keeps them all until the job ends.
     */
    async postTodos(kind: string, todos: readonly NewTodo[], options: JobOptions & CallOptions = {}): Promise<PostedJob> {
        const inputs = new Map<Sha256, Blob>();
        const posted: Todo[] = [];
        for (const todo of todos) {
            const files: Sha256[] = [];
            for (const file of todo.files ?? []) {
                const blob = await openFile(file);
                const sha256 = await sha256Of(blob, options.signal);
                files.push(sha256);
                inputs.set(sha256, blob);
            }
            posted.push({ input: await documentOf(todo.input, inputs, options.signal), files });
        }
        return this.postServed(kind, posted, inputs, options);
    }

    /**
     * Posts a job of one todo whose input files the pool's store already holds, by sha256 (`upload`). Its input goes to
     * the store too, as a JSON document: the job then needs nothing of this client.
     */
    postUploaded(kind: string, input: unknown, files: Sha256[], options: JobOptions & CallOptions = {}): Promise<PostedJob> {
        return this.postUploadedTodos(kind, [{ input, files }], options);
    }

    /**
     * Posts a job of several todos whose input files the pool's store already holds, as `postTodos` posts a job of several
     * todos and `postUploaded` one of a todo: each todo's input goes to the store too, and the job then needs nothing of
     * this client.
     */
    async postUploadedTodos(kind: string, todos: readonly UploadedTodo[], options: JobOptions & CallOptions = {}): Promise<PostedJob> {
        const inputs = new Map<Sha256, Blob>();
        const posted: Todo[] = [];
        for (const todo of todos) posted.push({ input: await documentOf(todo.input, inputs, options.signal), files: todo.files ?? [] });
        for (const [sha256, blob] of inputs) await uploadFile(this.api, blob, sha256, options.signal);
        return this.postServed(kind, posted, inputs, options);
    }

    /** Stops serving the jobs this client posted, and copying their files to the store: a worker can no longer get their input files from it, nor hand it their loot. */
    close(): void {
        this.stopping.abort();
    }

    private async postServed(kind: string, todos: Todo[], inputs: ReadonlyMap<Sha256, Blob>, options: JobOptions & CallOptions): Promise<PostedJob> {
        const { model, requirements, priority, timeoutSeconds, maxAttempts, idempotencyKey, tags, clientAwaySeconds } = options;
        const request: PostJobRequest = { kind, todos, model, requirements, priority, timeoutSeconds, maxAttempts, idempotencyKey, tags, clientAwaySeconds };
        const job = await this.api.send<Job>("POST", this.api.poolPath("/jobs"), request, options.signal);
        // Until the job ends, the client serves it: its input files, and its loot.
        if (!hasEnded(job)) void serveJob(this.following, this.api, this.copies, job.id, inputs, this.lootFolder, defaultDirectOptions, this.stopping.signal);
        return new PostedJob(this, job);
    }

    /** A job of this key's account, as the server holds it now. */
    get(jobId: string, options: CallOptions = {}): Promise<Job> {
        return this.api.send<Job>("GET", this.jobPath(jobId), undefined, options.signal);
    }

    /** A handle on a job posted before, to follow it or collect its result. */
    async find(jobId: string, options: CallOptions = {}): Promise<PostedJob> {
        return new PostedJob(this, await this.get(jobId, options));
    }

    cancel(jobId: string, options: CallOptions = {}): Promise<Job> {
        return this.api.send<Job>("POST", this.jobPath(jobId, "/cancel"), undefined, options.signal);
    }

    /**
     * The jobs of this key's account in the pool, newest first: those in `states`, or all of them when left out, and of
     * those, the ones that carry every one of `tags`. A quest giver that started again finds the jobs it left this way,
     * such as those still open (`openStates`), or those it tagged, to follow them (`find`) or cancel them. It asks for a
     * page at a time, as it goes.
     */
    async *list(options: CallOptions & { states?: readonly JobState[]; tags?: readonly string[] } = {}): AsyncGenerator<JobSummary, void, undefined> {
        const search = new URLSearchParams({ limit: String(jobPageLimit) });
        for (const state of new Set(options.states ?? [])) search.append("state", state);
        for (const tag of new Set(options.tags ?? [])) search.append("tag", tag);
        for (;;) {
            const page = await this.api.send<JobPage>("GET", this.api.poolPath(`/jobs?${search}`), undefined, options.signal);
            yield* page.jobs;
            if (page.next === null) return;
            search.set("before", page.next);
        }
    }

    /**
     * The job's events, from its state now to its end: `state` at each change, `progress` as the worker reports it, then
     * `end`. They come over the client's one connection to the pool, shared by all the jobs it follows. Should it drop,
     * the client follows the job again, from its state then.
     */
    async *events(jobId: string, options: CallOptions = {}): AsyncGenerator<JobEvent, void, undefined> {
        const { signal } = options;
        signal?.throwIfAborted();
        const told = new Told<ClientEvent | { type: "connectFailed"; error: unknown }>();
        const leave = this.following.follow(jobId, { serve: false, event: (event) => told.push(event), connectFailed: (error) => told.push({ type: "connectFailed", error }) });
        try {
            for (;;) {
                const event = await told.next(signal);
                // The socket says nothing of why it was refused; the job itself does: no such job, or a key that may not see it.
                if (event.type === "connectFailed") {
                    await this.get(jobId, options);
                    throw event.error;
                }
                if (event.type === "error") {
                    await this.get(jobId, options);
                    throw new Error(event.message);
                }
                if (event.type === "signal") continue;
                yield event;
                if (event.type === "end") return;
            }
        } finally {
            leave();
        }
    }

    /** Uploads a file to the pool's store, unless it holds it already, and returns its sha256. A big file goes in parts, and is never held in memory. A pool with no store refuses it (`noStore`). */
    async upload(file: FileInput, options: CallOptions & { sha256?: Sha256 } = {}): Promise<Sha256> {
        const blob = await openFile(file);
        const sha256 = options.sha256 ?? (await sha256Of(blob, options.signal));
        await uploadFile(this.api, blob, sha256, options.signal);
        return sha256;
    }

    /**
     * Downloads a file, such as a job's output, to `destination`: from the loot folder if it came there directly, else from
     * the pool's store, going on from where a broken connection, or an earlier try, stopped. Either way it checks its sha256.
     * A file the store deleted once its time was over (the job's `keptUntil`) is refused as `gone`.
     */
    async download(sha256: Sha256, destination: string, options: CallOptions & { onProgress?: (bytes: number) => void } = {}): Promise<void> {
        const arrived = await this.arrived(sha256);
        if (arrived !== null) return copyFile(arrived, sha256, destination, options.signal);
        return downloadFile(this.api.fetch, this.fileRequest(sha256), sha256, destination, options);
    }

    /** Reads a file into memory, such as a small output, from the loot folder or the pool's store, as `download` does, and checks its sha256. */
    async readFile(sha256: Sha256, options: CallOptions = {}): Promise<Uint8Array> {
        const arrived = await this.arrived(sha256);
        if (arrived !== null) return readFile(arrived, sha256);
        return fetchFile(this.api.fetch, this.fileRequest(sha256), sha256, { signal: options.signal });
    }

    /** The request for a file in the pool's store, with a Range when given. */
    private fileRequest(sha256: Sha256): DownloadRequest {
        return (headers) => [this.fileUrl(sha256), { headers: { ...this.api.authorization(), ...headers } }];
    }

    /** The file in the loot folder, if it came there directly from a worker. */
    private async arrived(sha256: Sha256): Promise<string | null> {
        if (!/^[0-9a-f]{64}$/.test(sha256)) return null;
        const path = join(this.lootFolder, sha256);
        return (await stat(path).catch(() => null))?.isFile() === true ? path : null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The pool's models. Any key of the pool reads them; the pool's owner adds them, with their own account key or one of
    // their quest givers' keys: an agent finds it needs a model and adds it (CONTEXT.md, decision 30).

    listModels(options: CallOptions = {}): Promise<Model[]> {
        return this.api.send<Model[]>("GET", this.api.poolPath("/models"), undefined, options.signal);
    }

    getModel(name: string, options: CallOptions = {}): Promise<Model> {
        return this.api.send<Model>("GET", this.modelPath(name), undefined, options.signal);
    }

    /** A model's versions, newest first. */
    listModelVersions(name: string, options: CallOptions = {}): Promise<ModelVersion[]> {
        return this.api.send<ModelVersion[]>("GET", this.modelPath(name, "/versions"), undefined, options.signal);
    }

    getModelVersion(name: string, version: number, options: CallOptions = {}): Promise<ModelVersion> {
        return this.api.send<ModelVersion>("GET", this.modelPath(name, `/versions/${version}`), undefined, options.signal);
    }

    /** Adds a version to a model, or the model itself, and points its name at the version. Adding the same version again changes nothing and returns the current one. */
    addModelVersion(name: string, version: NewModelVersion, options: CallOptions = {}): Promise<ModelVersion> {
        return this.api.send<ModelVersion>("POST", this.modelPath(name, "/versions"), version, options.signal);
    }

    /** Points a model's name at another of its versions, such as an older one to go back to. */
    setCurrentModelVersion(name: string, version: number, options: CallOptions = {}): Promise<Model> {
        return this.api.send<Model>("PUT", this.modelPath(name, "/current"), { version } satisfies SetCurrentVersionRequest, options.signal);
    }

    /**
     * Adds a model whose files are on the Hugging Face hub: their hashes come from the hub's metadata, and workers download
     * them from the hub. `pathsByRole` picks the repository's files, such as `{ diffusion: "model.safetensors" }`, and each
     * keeps its path in the repository as its path in the version's folder on a peon, where files that find each other by
     * name find each other. The version's licence is the hub's unless `version` gives one, and its source the repository
     * at its commit.
     */
    async addHuggingFaceModel(name: string, repo: string, pathsByRole: Record<string, string>, version: Omit<NewModelVersion, "files">, options: CallOptions & { revision?: string; hub?: HuggingFace } = {}): Promise<ModelVersion> {
        const hub = options.hub ?? new HuggingFace({ fetch: this.api.fetch });
        const model = await hub.read(repo, options.revision, options);
        const files = await hub.files(model, pathsByRole, options);
        return this.addModelVersion(name, { ...version, files, licence: version.licence ?? model.licence, source: version.source ?? `huggingface:${repo}@${model.commit}` }, options);
    }

    /**
     * Adds a model whose files are only on this machine: hashes them, uploads those the pool lacks to its store (in parts
     * when big), and adds the version. `filesByRole` names them, such as `{ diffusion: "./model.safetensors" }`. Each keeps
     * its own name as its path in the version's folder on a peon, where files that find each other by name find each
     * other, unless it is given one, as `{ model: { file: "./export/model.onnx", path: "onnx/model.onnx" } }`; bytes with no
     * name, given none, leave the version's files without paths, as versions were before files had them. The pool needs a
     * store for this: a model's files go there, for any worker to download.
     */
    async addLocalModel(name: string, filesByRole: Record<string, FileInput | LocalModelFile>, version: Omit<NewModelVersion, "files">, options: CallOptions & { log?: (line: string) => void } = {}): Promise<ModelVersion> {
        const { log, signal } = options;
        const files: NewModelVersion["files"] = [];
        for (const [role, given] of Object.entries(filesByRole)) {
            const { file, path } = isLocalModelFile(given) ? given : { file: given, path: undefined };
            const blob = await openFile(file);
            const label = nameOf(file) ?? path ?? role;
            log?.(`Hashing ${label} (${blob.size} bytes)…`);
            const sha256 = await sha256Of(blob, signal);
            log?.(`Uploading ${label}, unless the pool has it…`);
            await uploadFile(this.api, blob, sha256, signal);
            files.push({ role, sha256, size: blob.size, path: path ?? nameOf(file) });
        }
        const named = files.every((file) => typeof file.path === "string");
        return this.addModelVersion(name, { ...version, files: named ? files : files.map(({ path: _, ...file }) => file) }, options);
    }

    private jobPath(jobId: string, rest = ""): string {
        return this.api.poolPath(`/jobs/${encodeURIComponent(jobId)}${rest}`);
    }

    private modelPath(name: string, rest = ""): string {
        return this.api.poolPath(`/models/${encodeURIComponent(name)}${rest}`);
    }

    /** A file of the pool's store; `redirect=1` lets the server send the bytes straight from the store. */
    private fileUrl(sha256: Sha256): URL {
        return this.api.url(this.api.poolPath(`/files/${sha256}?redirect=1`));
    }
}

/** A job this client posted or found: its id, and the last state seen of it. */
export class PostedJob {
    #job: Job;

    constructor(private readonly client: TaivernsClient, job: Job) {
        this.#job = job;
    }

    get id(): string {
        return this.#job.id;
    }

    /** The job as last seen. */
    get job(): Job {
        return this.#job;
    }

    /** Progress as the worker reports it, until the job ends. */
    async *progress(options: CallOptions = {}): AsyncGenerator<Progress, void, undefined> {
        for await (const event of this.client.events(this.id, options)) {
            if (event.type === "progress") yield event.progress;
            else this.#job = event.job;
        }
    }

    /**
     * Waits for a job of one todo to end, and reads its result: its output as `T`, with the seed and settings it ran
     * with, and its output files by sha256. A `JobFailedError` if it failed or was cancelled. A job of several todos is
     * read with `results`.
     */
    async result<T = Json>(options: CallOptions = {}): Promise<TodoOutput<T>> {
        if (this.#job.todos.length !== 1) throw new Error(`The job ${this.id} has ${this.#job.todos.length} todos: read them with results().`);
        await this.ended(options);
        if (this.#job.state !== "succeeded") throw new JobFailedError(this.#job);
        const [todo] = await this.results<T>(options);
        // A job of one todo that failed failed as a whole.
        if (todo === undefined || todo.error !== null) throw new JobFailedError(this.#job);
        return todo;
    }

    /**
     * Waits for the job to end, and reads each todo's result, in their order: its output as `T`, with the seed and
     * settings it ran with, and its output files by sha256; or, for a todo that failed, its error. A `JobFailedError` if
     * the job failed as a whole, or was cancelled, with no result: every todo failing gives the result still.
     */
    async results<T = Json>(options: CallOptions = {}): Promise<(TodoOutput<T> | TodoFailure)[]> {
        await this.ended(options);
        const result = this.#job.result;
        if (result === null) throw new JobFailedError(this.#job);
        const read: (TodoOutput<T> | TodoFailure)[] = [];
        for (const todo of result.todos) {
            if (todo.error !== null) read.push({ output: null, seed: null, parameters: null, files: [], error: todo.error });
            else {
                const document = todo.output === null ? null : (JSON.parse(new TextDecoder().decode(await this.client.readFile(todo.output.sha256, options))) as OutputDocument);
                read.push({ output: (document?.output ?? null) as T, seed: document?.seed ?? null, parameters: document?.parameters ?? null, files: todo.files, error: null });
            }
        }
        return read;
    }

    private async ended(options: CallOptions): Promise<void> {
        if (!hasEnded(this.#job)) { for await (const event of this.client.events(this.id, options)) if (event.type !== "progress") this.#job = event.job; }
    }

    async cancel(options: CallOptions = {}): Promise<Job> {
        return (this.#job = await this.client.cancel(this.id, options));
    }

    async refresh(options: CallOptions = {}): Promise<Job> {
        return (this.#job = await this.client.get(this.id, options));
    }
}

/** What a follower was told, taken in order. */
class Told<T> {
    private readonly told: T[] = [];
    private waiter: ((value: T) => void) | null = null;

    push(value: T): void {
        if (this.waiter === null) this.told.push(value);
        else {
            this.waiter(value);
            this.waiter = null;
        }
    }

    next(signal: AbortSignal | undefined): Promise<T> {
        const value = this.told.shift();
        if (value !== undefined) return Promise.resolve(value);
        signal?.throwIfAborted();
        return new Promise((resolve, reject) => {
            const abort = () => {
                this.waiter = null;
                reject(signal!.reason);
            };
            signal?.addEventListener("abort", abort, { once: true });
            this.waiter = (value) => {
                signal?.removeEventListener("abort", abort);
                resolve(value);
            };
        });
    }
}

/** A todo's input as a JSON document, which `inputs` then holds to hand over; null for none. */
async function documentOf(input: unknown, inputs: Map<Sha256, Blob>, signal: AbortSignal | undefined): Promise<JsonFile | null> {
    if (input === undefined || input === null) return null;
    const blob = new Blob([JSON.stringify(input)], { type: "application/json" });
    const sha256 = await sha256Of(blob, signal);
    inputs.set(sha256, blob);
    return { sha256, size: blob.size };
}
