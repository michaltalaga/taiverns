// A quest giver: posts jobs to one pool (a tAIvern) with a client key of that pool, follows them, and collects their
// results. The core is untyped, a kind and its JSON; a kind's package of contracts puts typed jobs on top. It mirrors
// Taiverns.Client, the .NET client (DESIGN.md, "The clients").

import { setTimeout as delay } from "node:timers/promises";
import type { AddModelVersionRequest, Job, JobEvent, Json, Model, ModelVersion, PostJobRequest, Priority, Progress, Requirements, Sha256, SetCurrentVersionRequest } from "@taiverns/shared";
import { Api, type CallOptions, JobFailedError, type WebSocketConstructor } from "./api";
import { downloadFile, type FileInput, nameOf, openFile, readFile, sha256Of, uploadFile } from "./files";
import { HuggingFace } from "./hugging-face";
import type { JobResult } from "./wire";

export interface TaivernsClientOptions {
    /** The fetch to call the server with; the global one by default. */
    fetch?: typeof globalThis.fetch;
    /** The WebSocket to follow jobs with; the global one by default, which Node has from version 22. Another must take headers, as `new WebSocket(url, { headers })`. */
    WebSocket?: WebSocketConstructor;
}

/** How a job is to be run. Left out, each takes the server's default: no model, no requirements, batch priority, no timeout, three attempts. */
export interface JobOptions {
    /** A model of the pool, by name ("my-image-model"), or one of its versions ("my-image-model@2"). */
    model?: string;
    /** What the worker's machine must have, over the model version's own requirements. */
    requirements?: Requirements;
    priority?: Priority;
    /** How long one attempt may run, from its offer. */
    timeoutSeconds?: number;
    /** How many attempts in all before the job fails. */
    maxAttempts?: number;
    /** Posting again with the same key returns the job already posted. */
    idempotencyKey?: string;
}

export interface PostOptions extends JobOptions, CallOptions {
    /** Input files, uploaded first unless the pool holds them already. */
    files?: FileInput[];
}

/** A version to add to a model: what runs it, for which kinds, and the rest. A file with no url must be in the pool's file store. */
export type NewModelVersion = AddModelVersionRequest;

/** How long `events` waits before it follows a job again, when its connection dropped before the job ended. */
export const reconnectMs = 1000;

export function hasEnded(job: Job): boolean {
    return job.state === "succeeded" || job.state === "failed" || job.state === "cancelled";
}

/** A job's event, as the server sent it over the WebSocket. */
export function parseJobEvent(text: string): JobEvent {
    const event = JSON.parse(text) as JobEvent;
    if (event?.type !== "state" && event?.type !== "progress" && event?.type !== "end") throw new Error(`Not a job's event: ${text.slice(0, 200)}`);
    return event;
}

export class TaivernsClient {
    private readonly api: Api;

    /**
     * @param server The server's address, such as "https://taiverns.example".
     * @param pool The pool (the tAIvern) to post to, by id.
     * @param key A client key of that pool: a quest giver's.
     */
    constructor(server: string | URL, pool: string, key: string, options: TaivernsClientOptions = {}) {
        this.api = new Api(new URL(server), pool, key, options.fetch ?? globalThis.fetch.bind(globalThis), options.WebSocket);
    }

    get server(): URL {
        return this.api.server;
    }

    get pool(): string {
        return this.api.pool;
    }

    /** Posts a job: uploads the files the pool lacks, then posts the kind with its input, the kind's own JSON. */
    async post(kind: string, input?: unknown, options: PostOptions = {}): Promise<PostedJob> {
        const files: Sha256[] = [];
        for (const file of options.files ?? []) files.push(await this.upload(file, options));
        return this.postUploaded(kind, input, files, options);
    }

    /** Posts a job whose input files the pool already holds, by sha256 (`upload`). */
    async postUploaded(kind: string, input: unknown, files: Sha256[], options: JobOptions & CallOptions = {}): Promise<PostedJob> {
        const { model, requirements, priority, timeoutSeconds, maxAttempts, idempotencyKey } = options;
        const request: PostJobRequest = { kind, input: input as Json | undefined, files, model, requirements, priority, timeoutSeconds, maxAttempts, idempotencyKey };
        return new PostedJob(this, await this.api.send<Job>("POST", this.api.poolPath("/jobs"), request, options.signal));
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
     * The job's events, from its state now to its end: `state` at each change, `progress` as the worker reports it, then
     * `end`. Should the connection drop, it follows the job again and starts from its state then.
     */
    async *events(jobId: string, options: CallOptions = {}): AsyncGenerator<JobEvent, void, undefined> {
        const { signal } = options;
        const path = this.jobPath(jobId, "/events");
        for (;;) {
            let messages;
            try {
                messages = await this.api.connect(path, signal);
            } catch (error) {
                // The socket says nothing of why it was refused; the job itself does: no such job, or a key that may not see it.
                if (signal?.aborted !== true) await this.get(jobId, options);
                throw error;
            }
            try {
                for (let text = await messages.next(signal); text !== null; text = await messages.next(signal)) {
                    const event = parseJobEvent(text);
                    yield event;
                    if (event.type === "end") return;
                }
            } finally {
                messages.close();
            }
            const job = await this.get(jobId, options);
            if (hasEnded(job)) {
                yield { type: "end", job };
                return;
            }
            await delay(reconnectMs, undefined, { signal });
        }
    }

    /** Uploads a file to the pool, unless it holds it already, and returns its sha256. A big file goes in parts, and is never held in memory. */
    async upload(file: FileInput, options: CallOptions & { sha256?: Sha256 } = {}): Promise<Sha256> {
        const blob = await openFile(file);
        const sha256 = options.sha256 ?? (await sha256Of(blob, options.signal));
        await uploadFile(this.api, blob, sha256, options.signal);
        return sha256;
    }

    /** Downloads a file the pool holds, such as a job's output, to `destination`, resuming an earlier try, and checks its sha256. */
    download(sha256: Sha256, destination: string, options: CallOptions & { onProgress?: (bytes: number) => void } = {}): Promise<void> {
        return downloadFile(this.api.fetch, (headers) => [this.fileUrl(sha256), { headers: { ...this.api.authorization(), ...headers } }], sha256, destination, options);
    }

    /** Reads a file the pool holds into memory, such as a small output, and checks its sha256. */
    async readFile(sha256: Sha256, options: CallOptions = {}): Promise<Uint8Array> {
        return readFile(await this.api.fetch(this.fileUrl(sha256), { headers: this.api.authorization(), signal: options.signal }), sha256);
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
     * them from the hub. `pathsByRole` picks the repository's files, such as `{ diffusion: "model.safetensors" }`. The
     * version's licence is the hub's unless `version` gives one, and its source the repository at its commit.
     */
    async addHuggingFaceModel(name: string, repo: string, pathsByRole: Record<string, string>, version: Omit<NewModelVersion, "files">, options: CallOptions & { revision?: string; hub?: HuggingFace } = {}): Promise<ModelVersion> {
        const hub = options.hub ?? new HuggingFace({ fetch: this.api.fetch });
        const model = await hub.read(repo, options.revision, options);
        const files = await hub.files(model, pathsByRole, options);
        return this.addModelVersion(name, { ...version, files, licence: version.licence ?? model.licence, source: version.source ?? `huggingface:${repo}@${model.commit}` }, options);
    }

    /**
     * Adds a model whose files are only on this machine: hashes them, uploads those the pool lacks to its file store (in
     * parts when big), and adds the version. `filesByRole` names them, such as `{ diffusion: "./model.safetensors" }`.
     */
    async addLocalModel(name: string, filesByRole: Record<string, FileInput>, version: Omit<NewModelVersion, "files">, options: CallOptions & { log?: (line: string) => void } = {}): Promise<ModelVersion> {
        const { log, signal } = options;
        const files: NewModelVersion["files"] = [];
        for (const [role, file] of Object.entries(filesByRole)) {
            const blob = await openFile(file);
            const label = nameOf(file) ?? role;
            log?.(`Hashing ${label} (${blob.size} bytes)…`);
            const sha256 = await sha256Of(blob, signal);
            log?.(`Uploading ${label}, unless the pool has it…`);
            await uploadFile(this.api, blob, sha256, signal);
            files.push({ role, sha256, size: blob.size });
        }
        return this.addModelVersion(name, { ...version, files }, options);
    }

    private jobPath(jobId: string, rest = ""): string {
        return this.api.poolPath(`/jobs/${encodeURIComponent(jobId)}${rest}`);
    }

    private modelPath(name: string, rest = ""): string {
        return this.api.poolPath(`/models/${encodeURIComponent(name)}${rest}`);
    }

    /** A file of the pool; `redirect=1` lets the server send the bytes straight from the pool's bucket, when it signs links. */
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

    /** Waits for the job to end. Its result, its output read as `T`, if it succeeded; a `JobFailedError` if it failed or was cancelled. */
    async result<T = Json>(options: CallOptions = {}): Promise<JobResult<T>> {
        if (!hasEnded(this.#job)) for await (const event of this.client.events(this.id, options)) if (event.type !== "progress") this.#job = event.job;
        if (this.#job.state !== "succeeded" || this.#job.result === null) throw new JobFailedError(this.#job);
        return this.#job.result as JobResult<T>;
    }

    async cancel(options: CallOptions = {}): Promise<Job> {
        return (this.#job = await this.client.cancel(this.id, options));
    }

    async refresh(options: CallOptions = {}): Promise<Job> {
        return (this.#job = await this.client.get(this.id, options));
    }
}
