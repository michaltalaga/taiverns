// What the contract tests do around the client: an admin makes users, a user opens pools and makes keys, and a peon
// takes jobs. The peon is a small one in TypeScript, speaking the worker's protocol over its WebSocket, with a test
// plugin like the .NET one (workers/dotnet/tests/Taiverns.TestPlugin): a `test.echo` job's output is its input, with the sha256
// of each input file, and each input file comes back as an output file. The input may ask for `steps` (default 3), each
// reported as progress `stepMs` apart, and `fail` ({ message, code, retryable }) to fail after the steps.

import type { HeartbeatMessage, Job, JobOffer, Json, RegisterMessage, RunRecord, ServerMessage, Sha256, WorkerMessage } from "@taiverns/shared";
import { inject } from "vitest";
import { TaivernsClient } from "../../src/client";

export const testKind = "test.echo";
export const testPlugin = { name: "test", version: "1.2.0", kinds: [testKind] };

const { url, adminKey } = inject("taiverns");
export const serverUrl = url;

async function call<T>(method: string, path: string, key: string, body?: unknown): Promise<T> {
    const response = await fetch(new URL(path, url), { method, headers: { Authorization: `Bearer ${key}`, "Content-Type": "application/json" }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await response.text();
    if (!response.ok) throw new Error(`${method} ${path}: ${response.status} ${text}`);
    return JSON.parse(text) as T;
}

/** A user, with their account key. */
export class User {
    private constructor(readonly accountId: string, readonly accountKey: string) {}

    static async create(name: string): Promise<User> {
        const account = await call<{ id: string }>("POST", "/accounts", adminKey, { name });
        const own = await call<{ secret: string }>("POST", `/accounts/${account.id}/keys`, adminKey, { role: "account", name: `${name}'s own key` });
        return new User(account.id, own.secret);
    }

    /** Opens a private pool, owned by this user. */
    async openPool(name: string): Promise<string> {
        return (await call<{ id: string }>("POST", "/pools", this.accountKey, { name })).id;
    }

    async newKey(role: "client" | "worker" | "account", name: string, pool?: string): Promise<string> {
        return (await call<{ secret: string }>("POST", `/accounts/${this.accountId}/keys`, this.accountKey, { role, name, pool })).secret;
    }

    /** A quest giver: a client key of the pool, in a client. */
    async newClient(pool: string): Promise<TaivernsClient> {
        return new TaivernsClient(url, pool, await this.newKey("client", "a quest giver", pool));
    }

    /** A peon serving the pool with the test plugin, started. */
    async startPeon(pool: string): Promise<Peon> {
        return Peon.start(pool, await this.newKey("worker", "a peon"));
    }

    readJob(pool: string, id: string): Promise<Job> {
        return call<Job>("GET", `/pools/${pool}/jobs/${id}`, this.accountKey);
    }
}

/** A new user with a pool of their own and a quest giver posting to it. */
export async function newPool(name: string): Promise<{ user: User; pool: string; client: TaivernsClient }> {
    const user = await User.create(`${name}'s owner`);
    const pool = await user.openPool(name);
    return { user, pool, client: await user.newClient(pool) };
}

/** A peon with the test plugin, connected to one pool. It runs one job at a time, and records the ones it started. */
export class Peon {
    readonly started: string[] = [];
    private readonly socket: WebSocket;
    private readonly files: TaivernsClient;
    private cancelled = new Set<string>();
    private idle: ReturnType<typeof setInterval> | null = null;
    /** The job in hand, with its latest progress, which each heartbeat carries. */
    private current: HeartbeatMessage["job"] = null;

    private constructor(private readonly pool: string, private readonly key: string) {
        this.files = new TaivernsClient(url, pool, key);
        const address = new URL(`/pools/${encodeURIComponent(pool)}/workers/connect`, url);
        address.protocol = "ws:";
        this.socket = new WebSocket(address, { headers: { Authorization: `Bearer ${key}` } });
        this.socket.addEventListener("message", (event) => void this.receive(JSON.parse(String(event.data)) as ServerMessage));
    }

    static async start(pool: string, key: string): Promise<Peon> {
        const peon = new Peon(pool, key);
        await new Promise((resolve, reject) => {
            peon.socket.addEventListener("open", resolve, { once: true });
            peon.socket.addEventListener("error", () => reject(new Error("The peon couldn't connect.")), { once: true });
        });
        peon.send({ type: "register", workerVersion: "0.0.0", plugins: [testPlugin], machine: { gpus: [], ramTotalGb: 16, ramFreeGb: 8 }, loadedFiles: [], filesOnDisk: [], cache: null } satisfies RegisterMessage);
        peon.idle = setInterval(() => peon.heartbeat(), 1000);
        return peon;
    }

    /** Pulls the plug: its connection drops and its job is not reported. */
    stop(): void {
        if (this.idle !== null) clearInterval(this.idle);
        this.socket.close();
    }

    private send(message: WorkerMessage): void {
        if (this.socket.readyState === WebSocket.OPEN) this.socket.send(JSON.stringify(message));
    }

    private heartbeat(): void {
        this.send({ type: "heartbeat", job: this.current, loadedFiles: [], freeMemory: { ramGb: 8, vramGb: [] } });
    }

    private async receive(message: ServerMessage): Promise<void> {
        if (message.type === "registered") this.send({ type: "ready" });
        else if (message.type === "cancel") this.cancelled.add(`${message.jobId}#${message.attempt}`);
        else if (message.type === "offer") {
            this.current = { id: message.job.id, attempt: message.job.attempt, progress: null };
            await this.run(message.job);
            this.current = null;
            this.send({ type: "ready" });
        }
    }

    private async run(job: JobOffer): Promise<void> {
        this.started.push(job.id);
        const input = (job.input ?? {}) as { steps?: number; stepMs?: number; seed?: number; fail?: { message: string; code?: string; retryable?: boolean } };
        const steps = input.steps ?? 3;
        for (let step = 1; step <= steps; step++) {
            await new Promise((resolve) => setTimeout(resolve, input.stepMs ?? 0));
            if (this.cancelled.has(`${job.id}#${job.attempt}`)) return;
            this.current = { id: job.id, attempt: job.attempt, progress: { stage: "echo", step, steps, message: `step ${step} of ${steps}`, preview: null } };
            this.heartbeat();
        }
        const record: RunRecord = { plugin: testPlugin.name, pluginVersion: testPlugin.version, workerVersion: "0.0.0", model: job.model === null ? null : { id: `${job.model.name}@${job.model.version}`, files: job.model.files.map((file) => file.sha256) }, seed: input.seed ?? null, parameters: { steps }, timings: {} };
        if (input.fail !== undefined) {
            await call("POST", `/pools/${this.pool}/jobs/${job.id}/failed`, this.key, { attempt: job.attempt, error: input.fail, record });
            return;
        }
        const outputs: Sha256[] = [];
        for (const sha256 of job.files) outputs.push(await this.files.upload(await this.files.readFile(sha256)));
        const output = { input: job.input, files: job.files, model: record.model?.id ?? null } satisfies Json;
        await call("POST", `/pools/${this.pool}/jobs/${job.id}/done`, this.key, { attempt: job.attempt, result: { output, files: outputs }, record });
    }
}
