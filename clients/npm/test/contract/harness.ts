// What the contract tests do around the client: an admin makes users, a user opens pools and makes keys, and a peon
// takes jobs. The peon is a small one in TypeScript, speaking the worker's protocol over its WebSocket, with a test
// plugin like the .NET one (workers/dotnet/tests/Taiverns.TestPlugin): it runs each of a `test.echo` job's todos, whose
// output is its input, with the sha256 of each of its input files, and each of whose input files comes back as an output
// file. A todo's input may ask for `steps` (default 3), each reported as progress `stepMs` apart, and `fail` ({ message,
// code, retryable }) to fail after the steps: the todo alone, or the whole attempt when retryable, as the .NET peon does.
// Like the .NET peon, it gets a job's files, and its todos' input documents, from the pool's store or directly from its
// client, and hands the loot, with each todo's output document, back the same way (DESIGN.md, "Files").

import { randomUUID } from "node:crypto";
import { mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { type AccountStoreKind, type AuthorizeStoreResponse, connectionString, type HeartbeatMessage, type Job, type JobOffer, type Json, type OutputDocument, type RegisterMessage, type RunRecord, type ServerMessage, type Sha256, type TodoResult, type TransferPath, type WorkerMessage, workerProtocol } from "@taiverns/shared";
import { inject } from "vitest";
import { TaivernsError } from "../../src/api";
import { TaivernsClient } from "../../src/client";
import { sha256Of } from "../../src/files";
import { type DirectConnection, type DirectDescription, DirectPathError, DirectRefusedError, defaultDirectOptions, offer } from "../../src/transfer";

export const testKind = "test.echo";
export const testPlugin = { name: "test", version: "1.2.0", kinds: [testKind] };

const { url, adminKey, bucket } = inject("taiverns");
export const serverUrl = url;

async function call<T>(method: string, path: string, key: string, body?: unknown): Promise<T> {
    const response = await fetch(new URL(path, url), { method, headers: { Authorization: `Bearer ${key}`, "Content-Type": "application/json" }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await response.text();
    if (!response.ok) throw new Error(`${method} ${path}: ${response.status} ${text}`);
    return JSON.parse(text) as T;
}

const clients: TaivernsClient[] = [];

/** A client of the pool, made from its connection string, with a loot folder of its own; `closeClients` stops it serving its jobs. */
export async function newClient(pool: string, key: string): Promise<TaivernsClient> {
    const client = new TaivernsClient(connectionString(url, pool, key), { lootFolder: await mkdtemp(join(tmpdir(), "taiverns-npm-loot-")) });
    clients.push(client);
    return client;
}

/** Stops the clients made since the last call serving their jobs, as a test ends. */
export function closeClients(): void {
    for (const client of clients.splice(0)) client.close();
}

/** A user, with their account key. */
export class User {
    private constructor(readonly accountId: string, readonly accountKey: string) {}

    static async create(name: string): Promise<User> {
        const account = await call<{ id: string }>("POST", "/accounts", adminKey, { name, email: `${crypto.randomUUID()}@example.test` });
        const own = await call<{ secret: string }>("POST", `/accounts/${account.id}/keys`, adminKey, { role: "account", name: `${name}'s own key` });
        return new User(account.id, own.secret);
    }

    /** Opens a private pool, owned by this user. */
    async openPool(name: string): Promise<string> {
        return (await call<{ id: string }>("POST", "/pools", this.accountKey, { name })).id;
    }

    /** Connects the bucket in memory beside the server (fake-s3-server.mjs) as the pool's store. */
    async connectStore(pool: string): Promise<void> {
        await call("PUT", `/pools/${pool}/store`, this.accountKey, bucket);
    }

    /**
     * Connects a folder in the account in memory beside the server (fake-accounts-server.mjs) as the pool's store, as the
     * owner's browser does: asks the server where to sign in, signs in there, and follows the provider back to the
     * server, which goes on to the dashboard's Storage tab. Returns that address.
     */
    async connectAccountStore(pool: string, kind: AccountStoreKind): Promise<URL> {
        const { url: signIn } = await call<AuthorizeStoreResponse>("POST", `/pools/${pool}/store/authorize`, this.accountKey, { kind });
        const provider = await fetch(signIn, { redirect: "manual" });
        const back = await fetch(provider.headers.get("Location")!, { redirect: "manual" });
        return new URL(back.headers.get("Location")!, url);
    }

    /** A new key's secret: a quest giver key posts to `pool`, and a peon key has joined it, if it is given. */
    async newKey(role: "client" | "worker" | "account", name: string, pool?: string): Promise<string> {
        const body = role === "worker" ? { role, name, pools: pool === undefined ? [] : [pool] } : { role, name, pool };
        return (await call<{ secret: string }>("POST", `/accounts/${this.accountId}/keys`, this.accountKey, body)).secret;
    }

    /** A quest giver: a client key of the pool, in a client. */
    async newClient(pool: string): Promise<TaivernsClient> {
        return newClient(pool, await this.newKey("client", "a quest giver", pool));
    }

    /** A peon serving the pool with the test plugin, started. `direct: false`: it never connects directly to a quest giver, as when no path can be made. */
    async startPeon(pool: string, options: { direct?: boolean } = {}): Promise<Peon> {
        return Peon.start(pool, await this.newKey("worker", "a peon", pool), options.direct ?? true);
    }

    readJob(pool: string, id: string): Promise<Job> {
        return call<Job>("GET", `/pools/${pool}/jobs/${id}`, this.accountKey);
    }
}

/** A new user with a pool of their own and a quest giver posting to it; `store`: with the bucket in memory as the pool's store. */
export async function newPool(name: string, options: { store?: boolean } = {}): Promise<{ user: User; pool: string; client: TaivernsClient }> {
    const user = await User.create(`${name}'s owner`);
    const pool = await user.openPool(name);
    if (options.store === true) await user.connectStore(pool);
    return { user, pool, client: await user.newClient(pool) };
}

/** A failure the peon reports. */
class Failure extends Error {
    constructor(readonly code: string, message: string, readonly retryable: boolean) {
        super(message);
    }
}

/** No client serves the job. */
class ClientAway extends Error {}

type Heard = Extract<ServerMessage, { type: "signal" | "clientAway" }>;
type Said = Record<string, unknown>;

const saidOf = (message: Heard): Said => (message.type === "signal" && typeof message.signal === "object" && message.signal !== null && !Array.isArray(message.signal) ? (message.signal as Said) : {});

/** A peon with the test plugin, connected to one pool. It runs one job at a time, and records the ones it started. */
export class Peon {
    readonly started: string[] = [];
    private readonly socket: WebSocket;
    private readonly files: Promise<TaivernsClient>;
    private cancelled = new Set<string>();
    private idle: ReturnType<typeof setInterval> | null = null;
    /** The job in hand, with its latest progress, which each heartbeat carries. */
    private current: HeartbeatMessage["job"] = null;
    /** What the server passed on for the job in hand, and who waits for it. */
    private heard: Heard[] = [];
    private waiter: (() => void) | null = null;

    private constructor(private readonly pool: string, private readonly key: string, private readonly direct: boolean) {
        this.files = newClient(pool, key);
        const address = new URL(`/pools/${encodeURIComponent(pool)}/workers/connect`, url);
        address.protocol = "ws:";
        this.socket = new WebSocket(address, { headers: { Authorization: `Bearer ${key}` } });
        this.socket.addEventListener("message", (event) => void this.receive(JSON.parse(String(event.data)) as ServerMessage));
    }

    static async start(pool: string, key: string, direct: boolean): Promise<Peon> {
        const peon = new Peon(pool, key, direct);
        await new Promise((resolve, reject) => {
            peon.socket.addEventListener("open", resolve, { once: true });
            peon.socket.addEventListener("error", () => reject(new Error("The peon couldn't connect.")), { once: true });
        });
        peon.send({ type: "register", protocol: workerProtocol, workerVersion: "0.0.0", plugins: [testPlugin], machine: { gpus: [], ramTotalGb: 16, ramFreeGb: 8 }, loadedFiles: [], filesOnDisk: [], cache: null } satisfies RegisterMessage);
        peon.idle = setInterval(() => peon.heartbeat(), 1000);
        return peon;
    }

    /** Pulls the plug: its connection drops and its job is not reported. */
    stop(): void {
        if (this.idle !== null) clearInterval(this.idle);
        this.socket.close();
    }

    private send(message: WorkerMessage): boolean {
        if (this.socket.readyState !== WebSocket.OPEN) return false;
        this.socket.send(JSON.stringify(message));
        return true;
    }

    private heartbeat(): void {
        this.send({ type: "heartbeat", job: this.current, loadedFiles: [], freeMemory: { ramGb: 8, vramGb: [] } });
    }

    private async receive(message: ServerMessage): Promise<void> {
        if (message.type === "registered") this.send({ type: "ready" });
        else if (message.type === "cancel") this.cancelled.add(`${message.jobId}#${message.attempt}`);
        else if (message.type === "signal" || message.type === "clientAway") {
            if (this.current?.id !== message.jobId || this.current.attempt !== message.attempt) return;
            this.heard.push(message);
            this.waiter?.();
        } else if (message.type === "offer") {
            this.current = { id: message.job.id, attempt: message.job.attempt, progress: null };
            this.heard = [];
            await this.run(message.job);
            this.current = null;
            this.send({ type: "ready" });
        }
    }

    private async run(job: JobOffer): Promise<void> {
        this.started.push(job.id);
        const record: RunRecord = { plugin: testPlugin.name, pluginVersion: testPlugin.version, workerVersion: "0.0.0", model: job.model === null ? null : { id: `${job.model.name}@${job.model.version}`, files: job.model.files.map((file) => file.sha256) }, timings: {}, transfer: null };
        const work = await mkdtemp(join(tmpdir(), "taiverns-npm-peon-"));
        let inputs: TransferPath | null = null;
        try {
            inputs = await this.fetchInputs(job, work);
            const results: TodoResult[] = [];
            const loot = new Set<Sha256>();
            for (const [index, todo] of job.todos.entries()) {
                const input = (todo.input === null ? null : JSON.parse(await readFile(join(work, todo.input.sha256), "utf8"))) as { steps?: number; stepMs?: number; seed?: number; fail?: { message: string; code?: string; retryable?: boolean } } | null;
                const steps = input?.steps ?? 3;
                for (let step = 1; step <= steps; step++) {
                    await new Promise((resolve) => setTimeout(resolve, input?.stepMs ?? 0));
                    if (this.cancelled.has(`${job.id}#${job.attempt}`)) return;
                    this.current = { id: job.id, attempt: job.attempt, progress: { stage: "echo", step, steps, message: `step ${step} of ${steps}`, preview: null, todo: index + 1, todos: job.todos.length } };
                    this.heartbeat();
                }
                const fail = input?.fail;
                if (fail !== undefined && fail.retryable === true) throw new Failure(fail.code ?? "failed", fail.message, true);
                if (fail !== undefined) {
                    results.push({ output: null, files: [], error: { code: fail.code ?? "failed", message: fail.message, retryable: false } });
                    continue;
                }
                // Each input file comes back as loot, as it is, with the todo's output document.
                const document: OutputDocument = { output: { input: input as Json, files: todo.files, model: record.model?.id ?? null }, seed: input?.seed ?? null, parameters: { steps } };
                const bytes = new TextEncoder().encode(JSON.stringify(document));
                const sha256 = await sha256Of(bytes);
                await writeFile(join(work, sha256), bytes);
                for (const file of [sha256, ...todo.files]) loot.add(file);
                results.push({ output: { sha256, size: bytes.length }, files: todo.files, error: null });
            }
            const outputs = await this.handOver(job, work, [...loot]);
            record.transfer = inputs === null && outputs === null ? null : { inputs, outputs };
            await call("POST", `/pools/${this.pool}/jobs/${job.id}/done`, this.key, { attempt: job.attempt, result: { todos: results }, record });
        } catch (error) {
            const failure = error instanceof Failure ? error : new Failure("peon", error instanceof Error ? error.message : String(error), false);
            if (inputs !== null) record.transfer = { inputs, outputs: null };
            await call("POST", `/pools/${this.pool}/jobs/${job.id}/failed`, this.key, { attempt: job.attempt, error: { code: failure.code, message: failure.message, retryable: failure.retryable }, record });
        } finally {
            await rm(work, { recursive: true, force: true });
        }
    }

    /** Brings the job's input files and documents into `work`: from the store, else directly from the client, else through the store once the client put them there. */
    private async fetchInputs(job: JobOffer, work: string): Promise<TransferPath | null> {
        const wanted = [...new Set(job.todos.flatMap((todo) => (todo.input === null ? todo.files : [todo.input.sha256, ...todo.files])))];
        if (wanted.length === 0) return null;
        const files = await this.files;
        let missing: Sha256[] = [];
        for (const sha256 of wanted) await files.download(sha256, join(work, sha256)).catch(() => missing.push(sha256));
        if (missing.length === 0) return "store";
        try {
            const connection = await this.connect(job);
            if (connection !== null) {
                try {
                    for (const sha256 of missing) await connection.get(sha256, join(work, sha256));
                    return connection.path;
                } catch (error) {
                    if (error instanceof DirectRefusedError) throw new Failure("missingFiles", error.message, false);
                    if (!(error instanceof DirectPathError)) throw error;
                } finally {
                    await connection.close();
                }
                missing = (await Promise.all(missing.map(async (sha256) => ((await stat(join(work, sha256)).catch(() => null)) === null ? sha256 : null)))).filter((sha256) => sha256 !== null);
            }
            const reply = await this.ask(job, { type: "upload", files: missing }, (said) => said.type === "uploaded" || said.type === "notUploaded", null);
            if (reply === null || reply.type === "clientAway") throw new ClientAway();
            if (saidOf(reply).type !== "uploaded") throw new Failure("noDirectPath", `No direct path, and the client couldn't upload: ${String(saidOf(reply).message)}`, true);
            for (const sha256 of missing) await files.download(sha256, join(work, sha256));
            return "store";
        } catch (error) {
            if (error instanceof ClientAway) throw new Failure("clientAway", "The quest giver went away before it handed over the input files.", true);
            throw error;
        }
    }

    /** Hands the loot to the client, directly or through the store. */
    private async handOver(job: JobOffer, work: string, loot: readonly Sha256[]): Promise<TransferPath | null> {
        if (loot.length === 0) return null;
        try {
            const connection = await this.connect(job);
            if (connection !== null) {
                try {
                    for (const sha256 of loot) await connection.put(sha256, (await stat(join(work, sha256))).size, join(work, sha256));
                    return connection.path;
                } catch (error) {
                    if (!(error instanceof DirectPathError || error instanceof DirectRefusedError)) throw error;
                } finally {
                    await connection.close();
                }
            }
        } catch (error) {
            if (!(error instanceof ClientAway)) throw error;
        }
        const files = await this.files;
        try {
            for (const sha256 of loot) await files.upload(join(work, sha256), { sha256 });
        } catch (error) {
            if (error instanceof TaivernsError && error.code === "noStore") throw new Failure("noDirectPath", "No direct path to the quest giver, and no store to put the loot in.", true);
            throw error;
        }
        return "store";
    }

    /** Offers the client a direct connection: the connection, or null when no path is made. A ClientAway when no client serves the job. */
    private async connect(job: JobOffer): Promise<DirectConnection | null> {
        if (!this.direct) return null;
        const offered = await offer(defaultDirectOptions);
        try {
            const session = randomUUID();
            const reply = await this.ask(job, { type: "offer", session, description: offered.description }, (said) => said.session === session && (said.type === "answer" || said.type === "refused"), 2 * defaultDirectOptions.timeoutMs);
            if (reply?.type === "clientAway") throw new ClientAway();
            if (reply === null || saidOf(reply).type !== "answer") return null;
            return await offered.connect(saidOf(reply).description as DirectDescription).catch((error: unknown) => {
                if (error instanceof DirectPathError) return null;
                throw error;
            });
        } finally {
            await offered.close();
        }
    }

    /** Sends the client a signal, and waits for its answer that `wanted` picks, or word that it is away; null if `timeoutMs` passes first. */
    private async ask(job: JobOffer, said: Said, wanted: (said: Said) => boolean, timeoutMs: number | null): Promise<Heard | null> {
        this.heard = [];
        if (!this.send({ type: "signal", jobId: job.id, attempt: job.attempt, signal: said as Json })) throw new Failure("disconnected", "The peon's connection dropped.", true);
        const until = timeoutMs === null ? Infinity : Date.now() + timeoutMs;
        for (;;) {
            const found = this.heard.find((heard) => heard.type === "clientAway" || wanted(saidOf(heard)));
            if (found !== undefined) return found;
            if (Date.now() >= until) return null;
            await new Promise<void>((resolve) => {
                this.waiter = resolve;
                if (until !== Infinity) setTimeout(resolve, until - Date.now());
            });
            this.waiter = null;
        }
    }
}
