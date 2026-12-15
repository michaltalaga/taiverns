// What the tests share: calls to the server, a user with an account, a pool and keys, a worker and a quest giver
// over WebSockets, and a clock moved by hand.

import type { Account, AccountStoreKind, AddModelVersionRequest, AuthorizeStoreResponse, BeginSignInResponse, ClientEvent, CreatedKey, Job, JobOffer, Key, Json, JsonFile, Machine, Member, ModelVersion, Pool, PostJobRequest, Progress, Role, RunRecord, ServerMessage, SetupResponse, SignInProvider, TodoResult, TransferRecord, UploadResponse, WorkerMessage } from "@taiverns/shared";
import { workerProtocol } from "@taiverns/shared";
import { runDurableObjectAlarm, runInDurableObject } from "cloudflare:test";
import { env, exports } from "cloudflare:workers";
import { expect, vi } from "vitest";
import type { Clock } from "../src/board";
import type { DirectoryObject } from "../src/directory-object";
import type { PoolObject } from "../src/pool-object";
import type { FetchLike } from "../src/s3-store";
import { FakeS3 } from "./fake-s3";

export const origin = "http://taiverns.test";

/** The account key of the server's first admin, who set it up before the test began (setup.ts). */
export let adminKey = "";

/** Sets the server up, as its first admin does. */
export async function setUpServer(): Promise<void> {
    adminKey = (await expectJson<SetupResponse>(201, "POST", "/setup", null, { name: "the admin", email: "admin@example.test" })).key.secret;
}

/** An email no other user has. */
export function newEmail(name = "a user"): string {
    return `${name.replace(/[^a-z0-9]+/gi, "-")}-${crypto.randomUUID().slice(0, 8)}@example.test`.toLowerCase();
}

export function call(method: string, path: string, key: string | null, body?: unknown, headers: Record<string, string> = {}): Promise<Response> {
    const allHeaders: Record<string, string> = { ...headers };
    if (key !== null) allHeaders.Authorization = `Bearer ${key}`;
    if (body !== undefined) allHeaders["Content-Type"] = "application/json";
    return exports.default.fetch(new Request(origin + path, { method, headers: allHeaders, body: body === undefined ? null : JSON.stringify(body) }));
}

export async function callJson<T>(method: string, path: string, key: string | null, body?: unknown): Promise<{ status: number; body: T }> {
    const response = await call(method, path, key, body);
    return { status: response.status, body: (await response.json()) as T };
}

/** Calls the server and expects a status, returning the body. */
export async function expectJson<T>(status: number, method: string, path: string, key: string | null, body?: unknown): Promise<T> {
    const response = await callJson<T>(method, path, key, body);
    expect(response.status, JSON.stringify(response.body)).toBe(status);
    return response.body;
}

export interface User {
    account: Account;
    /** The account's own key, which manages its keys and pools. */
    key: CreatedKey;
    /** A private pool the user opened. */
    pool: Pool;
    /** A quest giver's key, which posts to the pool. */
    client: CreatedKey;
    /** A peon's key; its id is the worker's id. */
    worker: CreatedKey;
}

/** An admin makes a key for an account; a client key posts to `pool`. */
/** A key of the account's, made by an admin: a client key posting to `pool`, or a worker key that joins it. */
export async function newKey(accountId: string, role: Role, name: string, pool?: string): Promise<CreatedKey> {
    return expectJson<CreatedKey>(201, "POST", `/accounts/${accountId}/keys`, adminKey, role === "worker" ? { role, name, pools: pool === undefined ? undefined : [pool] } : { role, name, pool });
}

/** A worker key joins a pool its account belongs to, by its own user. */
export async function joinPool(user: User, poolId: string, keyId: string): Promise<Key> {
    return expectJson<Key>(200, "PUT", `/pools/${poolId}/keys/${keyId}`, user.key.secret);
}

/** An account, with its own key, a private pool it opened, and a client key for the pool and a worker key that joined it. */
export async function newUser(name = "a user"): Promise<User> {
    const account = await expectJson<Account>(201, "POST", "/accounts", adminKey, { name, email: newEmail(name) });
    const key = await newKey(account.id, "account", "the user's own key");
    const pool = await newPool(key.secret, "a pool");
    const client = await expectJson<CreatedKey>(201, "POST", `/accounts/${account.id}/keys`, key.secret, { role: "client", name: "a quest giver", pool: pool.id });
    const worker = await expectJson<CreatedKey>(201, "POST", `/accounts/${account.id}/keys`, key.secret, { role: "worker", name: "a peon", pools: [pool.id] });
    return { account, key, pool, client, worker };
}

/** An account key opens a pool for its account. */
export async function newPool(accountKey: string, name: string, isPublic = false): Promise<Pool> {
    return expectJson<Pool>(201, "POST", "/pools", accountKey, { name, public: isPublic });
}

/** The pool's owner adds another user's account to the pool. */
export async function addMember(owner: User, poolId: string, member: User): Promise<Member[]> {
    return expectJson<Member[]>(200, "POST", `/pools/${poolId}/members`, owner.key.secret, { accountId: member.account.id });
}

export async function postJob(poolId: string, key: string, job: PostJobRequest): Promise<Job> {
    return expectJson<Job>(201, "POST", `/pools/${poolId}/jobs`, key, job);
}

export async function getJob(poolId: string, key: string, jobId: string): Promise<Job> {
    return expectJson<Job>(200, "GET", `/pools/${poolId}/jobs/${jobId}`, key);
}

export async function sha256Of(bytes: Uint8Array | string): Promise<string> {
    const digest = await crypto.subtle.digest("SHA-256", typeof bytes === "string" ? new TextEncoder().encode(bytes) : bytes);
    return [...new Uint8Array(digest)].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

/** A JSON document, as a todo's input or output names it: by the sha256 and size of its bytes. The board never sees the bytes. */
export async function document(value: unknown): Promise<JsonFile> {
    const bytes = new TextEncoder().encode(JSON.stringify(value));
    return { sha256: await sha256Of(bytes), size: bytes.length };
}

/** Progress with no todo. */
export function progressOf(fields: Partial<Progress>): Progress {
    return { stage: null, step: null, steps: null, message: null, preview: null, todo: null, todos: null, ...fields };
}

/** The test plugin, as the fake peon declares it. */
export const testPlugin = { name: "test", version: "1.2.0", kinds: ["test.echo"] };

/** Adds a version of a model to the pool: by default, for the test plugin, with one made-up file to download from a made-up hub. */
export async function addModel(poolId: string, key: string, name: string, changes: Partial<AddModelVersionRequest> = {}, status = 201): Promise<ModelVersion> {
    const file = { role: "weights", sha256: await sha256Of(`the weights of ${name}`), size: 1000, url: `https://models.example/${name}/weights.bin` };
    return expectJson<ModelVersion>(status, "POST", `/pools/${poolId}/models/${name}/versions`, key, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: [file], ...changes });
}

/** A model version's files' hashes, as a worker reports the ones it has. */
export function filesOf(version: ModelVersion): string[] {
    return version.files.map((file) => file.sha256);
}

export function poolObject(poolId: string): DurableObjectStub<PoolObject> {
    return env.POOLS.get(env.POOLS.idFromName(poolId));
}

export class ManualClock implements Clock {
    constructor(public time: number) {}

    now(): number {
        return this.time;
    }

    advance(seconds: number): void {
        this.time += seconds * 1000;
    }
}

/** The pools' boards share a clock that starts at 2100-01-01, far ahead of the real time, so that the runtime never fires an alarm set by it on its own: tests run alarms with runAlarm. */
export async function useManualClock(...poolIds: string[]): Promise<ManualClock> {
    const clock = new ManualClock(Date.UTC(2100, 0, 1));
    for (const poolId of poolIds) {
        await runInDurableObject(poolObject(poolId), (instance: PoolObject) => {
            instance.clock = clock;
        });
    }
    return clock;
}

/** The pool's board reaches buckets being connected as its store through `fetch`, in place of the network. */
export async function useStoreFetch(poolId: string, fetch: FetchLike): Promise<void> {
    await runInDurableObject(poolObject(poolId), (instance: PoolObject) => {
        instance.fetcher = fetch;
    });
}

/** The stores in memory used in this test, buckets and accounts' providers, by origin. The Cloudflare Worker reaches a store with its own `fetch`, which goes to them. */
const stores = new Map<string, { fetch: FetchLike }>();

/** Reaches the stores in memory, by the request's origin, in place of the network. */
export const storesFetch: FetchLike = async (request) => {
    const store = stores.get(new URL(request.url).origin);
    if (store === undefined) throw new TypeError(`No store at ${new URL(request.url).origin}.`);
    return store.fetch(request);
};

/** The Cloudflare Worker's `fetch` reaches the store in memory at `origin`. */
export function useStore(origin: string, store: { fetch: FetchLike }): void {
    if (stores.size === 0) vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => storesFetch(new Request(input, init)));
    stores.set(origin, store);
}

/** Connects a bucket in memory, of its own, as the user's pool's store, and returns it. */
export async function connectStore(user: User): Promise<FakeS3> {
    const fake = new FakeS3({ endpoint: `https://store-${stores.size + 1}.test`, bucket: "my-bucket", accessKeyId: "my-access-key-id", secretAccessKey: "my-secret-access-key", region: "auto" });
    useStore(fake.credentials.endpoint, fake);
    await useStoreFetch(user.pool.id, fake.fetch);
    const { endpoint, bucket, accessKeyId, secretAccessKey, region } = fake.credentials;
    await expectJson(201, "PUT", `/pools/${user.pool.id}/store`, user.key.secret, { endpoint, bucket, accessKeyId, secretAccessKey, region });
    return fake;
}

/**
 * The owner signs in to the account in memory for the pool's store, as their browser would: asks the server where to,
 * signs in there, and follows the provider back to the server. Returns where the server sent the browser on.
 */
export async function signInStore(user: User, kind: AccountStoreKind, account: { origin: string; fetch: FetchLike; signIn(url: string): string }): Promise<URL> {
    useStore(account.origin, account);
    await useStoreFetch(user.pool.id, storesFetch);
    const { url } = await expectJson<AuthorizeStoreResponse>(200, "POST", `/pools/${user.pool.id}/store/authorize`, user.key.secret, { kind });
    const back = await exports.default.fetch(new Request(account.signIn(url), { redirect: "manual" }));
    expect(back.status, await back.clone().text()).toBe(303);
    return new URL(back.headers.get("Location")!);
}

export function directoryObject(): DurableObjectStub<DirectoryObject> {
    return env.DIRECTORY.get(env.DIRECTORY.idFromName("directory"));
}

/** The directory's clock, moved by hand, from 2100-01-01. */
export async function useDirectoryClock(): Promise<ManualClock> {
    const clock = new ManualClock(Date.UTC(2100, 0, 1));
    await runInDurableObject(directoryObject(), (instance: DirectoryObject) => {
        instance.clock = clock;
    });
    return clock;
}

/** The directory reaches the providers users sign in with through `fetch`, in place of the network. */
export async function useSignInFetch(fetch: FetchLike): Promise<void> {
    await runInDurableObject(directoryObject(), (instance: DirectoryObject) => {
        instance.fetcher = fetch;
    });
}

/** A random verifier, as a browser makes one to sign in with. */
export function newVerifier(): string {
    return `verifier-${crypto.randomUUID()}-${crypto.randomUUID()}`;
}

/**
 * A user signs in with a provider in memory, as their browser would: asks the server where to, with the browser's
 * verifier, signs in there, and follows the provider back to the server. Returns where the server sent the browser on.
 */
export async function signInWith(provider: SignInProvider, account: { fetch: FetchLike; signIn(url: string): string }, verifier: string): Promise<URL> {
    await useSignInFetch(account.fetch);
    const { url } = await expectJson<BeginSignInResponse>(200, "POST", `/sign-in/${provider}`, null, { verifier });
    const back = await exports.default.fetch(new Request(account.signIn(url), { redirect: "manual" }));
    expect(back.status, await back.clone().text()).toBe(303);
    return new URL(back.headers.get("Location")!);
}

/** Forgets the stores connected in a test, once it is over. */
export function forgetStores(): void {
    stores.clear();
}

/** Uploads the bytes to the user's pool, as a client would: asks for a plan, sends them to its store, and completes it. Returns their sha256. */
export async function uploadTo(user: User, bytes: Uint8Array): Promise<string> {
    const sha256 = await sha256Of(bytes);
    const asked = await expectJson<UploadResponse>(200, "POST", `/pools/${user.pool.id}/files`, user.client.secret, { sha256, size: bytes.length });
    if (asked.upload === null) return sha256;
    const [part] = asked.upload.parts;
    expect((await fetch(new Request(part!.url, { method: part!.method, headers: part!.headers, body: bytes }))).ok).toBe(true);
    const completed = await exports.default.fetch(new Request(asked.upload.complete!.url, { method: "POST", headers: asked.upload.complete!.headers }));
    expect(completed.status, await completed.clone().text()).toBe(201);
    return sha256;
}

/** Runs the pool's alarm now, and says whether one was set. */
export function runAlarm(poolId: string): Promise<boolean> {
    return runDurableObjectAlarm(poolObject(poolId));
}

export function at(clock: ManualClock, seconds: number): string {
    return new Date(clock.time + seconds * 1000).toISOString();
}

/** A WebSocket's messages, in order, each taken once, and how it closed. */
class Inbox<T> {
    private readonly received: T[] = [];
    private readonly waiting: ((message: T) => void)[] = [];
    private readonly arrivals: (() => void)[] = [];
    readonly closed: Promise<{ code: number; reason: string }>;

    constructor(readonly socket: WebSocket) {
        socket.addEventListener("message", (event) => {
            const message = JSON.parse(event.data as string) as T;
            const waiter = this.waiting.shift();
            if (waiter === undefined) this.received.push(message);
            else waiter(message);
            for (const arrived of this.arrivals.splice(0)) arrived();
        });
        this.closed = new Promise((resolve) => socket.addEventListener("close", (event) => resolve({ code: event.code, reason: event.reason })));
    }

    next(): Promise<T> {
        const message = this.received.shift();
        return message === undefined ? new Promise((resolve) => this.waiting.push(resolve)) : Promise.resolve(message);
    }

    /** Messages that arrived and weren't taken. */
    get unread(): readonly T[] {
        return this.received;
    }

    /** Waits, taking nothing, until as many messages as `count` arrived and weren't taken. */
    async holding(count: number): Promise<void> {
        while (this.received.length < count) await new Promise<void>((resolve) => this.arrivals.push(resolve));
    }
}

async function openSocket(path: string, key: string): Promise<WebSocket> {
    const response = await call("GET", path, key, undefined, { Upgrade: "websocket" });
    const socket = response.webSocket;
    if (socket === null) throw new Error(`No WebSocket from ${path}: ${response.status} ${await response.text()}`);
    socket.accept();
    return socket;
}

export const machine: Machine = { gpus: [{ name: "a test GPU", backends: ["cuda", "vulkan"], vramTotalGb: 8, vramFreeGb: 7 }], ramTotalGb: 32, ramFreeGb: 20 };

export const workerVersion = "0.1.0";

export const record: RunRecord = { plugin: "test", pluginVersion: "1.2.0", workerVersion, model: null, timings: { run: 1500 }, transfer: null };

/** Output documents and files handed to the client directly, which the store then needn't hold. */
export const handedOver: TransferRecord = { inputs: null, outputs: "local" };

/** A fake peon on the other end of `GET /pools/{pool}/workers/connect`. */
export class TestWorker {
    private readonly inbox: Inbox<ServerMessage>;

    private constructor(socket: WebSocket) {
        this.inbox = new Inbox(socket);
    }

    static async connect(poolId: string, key: string): Promise<TestWorker> {
        return new TestWorker(await openSocket(`/pools/${poolId}/workers/connect`, key));
    }

    /** Connects, registers with a test plugin, and says it is ready. */
    static async start(poolId: string, key: string, options: Partial<Omit<Extract<WorkerMessage, { type: "register" }>, "type">> = {}): Promise<TestWorker> {
        const worker = await TestWorker.connect(poolId, key);
        await worker.register(options);
        return worker;
    }

    send(message: WorkerMessage): void {
        this.inbox.socket.send(JSON.stringify(message));
    }

    next(): Promise<ServerMessage> {
        return this.inbox.next();
    }

    async expect<T extends ServerMessage["type"]>(type: T): Promise<Extract<ServerMessage, { type: T }>> {
        const message = await this.next();
        expect(message.type, JSON.stringify(message)).toBe(type);
        return message as Extract<ServerMessage, { type: T }>;
    }

    async register(options: Partial<Omit<Extract<WorkerMessage, { type: "register" }>, "type">> = {}): Promise<void> {
        this.send({ type: "register", protocol: workerProtocol, workerVersion, plugins: [testPlugin], machine, loadedFiles: [], filesOnDisk: [], cache: null, ...options });
        await this.expect("registered");
    }

    /** Says it is ready, and returns the job it is offered, or null when it is told to wait. */
    async ready(): Promise<JobOffer | null> {
        this.send({ type: "ready" });
        const message = await this.next();
        if (message.type === "waiting") return null;
        expect(message.type, JSON.stringify(message)).toBe("offer");
        return (message as Extract<ServerMessage, { type: "offer" }>).job;
    }

    /** Says it took a job in another pool. */
    async busy(): Promise<void> {
        this.send({ type: "busy" });
        await this.expect("busyAck");
    }

    async heartbeat(job: { id: string; attempt: number; progress?: Progress | null } | null): Promise<Extract<ServerMessage, { type: "heartbeatAck" }>> {
        this.send({ type: "heartbeat", job: job === null ? null : { progress: null, ...job }, loadedFiles: [], freeMemory: { ramGb: 20, vramGb: [7] } });
        return this.expect("heartbeatAck");
    }

    get unread(): readonly ServerMessage[] {
        return this.inbox.unread;
    }

    /** How the server closed the connection, when it does. */
    get closed(): Promise<{ code: number; reason: string }> {
        return this.inbox.closed;
    }

    close(): void {
        this.inbox.socket.close(1000, "The test is done.");
    }
}

/**
 * A quest giver's connection, `GET /pools/{pool}/events`, over which it follows jobs; serving some of them too, which
 * brings the worker's signals for them.
 */
export class JobWatcher {
    private readonly inbox: Inbox<ClientEvent>;

    private constructor(socket: WebSocket) {
        this.inbox = new Inbox(socket);
    }

    /** Connects, following nothing yet. */
    static async connect(poolId: string, key: string): Promise<JobWatcher> {
        return new JobWatcher(await openSocket(`/pools/${poolId}/events`, key));
    }

    /** Connects and follows one job, serving it or not. Its answer, the job's state, is the first event. */
    static async open(poolId: string, key: string, jobId: string, serving = false): Promise<JobWatcher> {
        const watcher = await JobWatcher.connect(poolId, key);
        await watcher.follow([jobId], serving);
        return watcher;
    }

    /**
     * Follows the jobs, and waits, taking nothing, until the server has answered each: by the time it has, the pool
     * counts the jobs as followed.
     */
    async follow(jobIds: string[], serve = false): Promise<void> {
        const count = this.inbox.unread.length + new Set(jobIds).size;
        this.inbox.socket.send(JSON.stringify({ type: "follow", jobs: jobIds, serve }));
        await this.inbox.holding(count);
    }

    /** Stops following the jobs. The server doesn't answer. */
    unfollow(jobIds: string[]): void {
        this.inbox.socket.send(JSON.stringify({ type: "unfollow", jobs: jobIds }));
    }

    /** Sends any text, as a client that breaks the protocol would. */
    sendText(text: string): void {
        this.inbox.socket.send(text);
    }

    next(): Promise<ClientEvent> {
        return this.inbox.next();
    }

    async expect<T extends ClientEvent["type"]>(type: T): Promise<Extract<ClientEvent, { type: T }>> {
        const event = await this.next();
        expect(event.type, JSON.stringify(event)).toBe(type);
        return event as Extract<ClientEvent, { type: T }>;
    }

    /** Sends a signal to the worker holding the job. */
    signal(jobId: string, attempt: number, signal: Json): void {
        this.inbox.socket.send(JSON.stringify({ type: "signal", jobId, attempt, signal }));
    }

    get unread(): readonly ClientEvent[] {
        return this.inbox.unread;
    }

    get closed(): Promise<{ code: number; reason: string }> {
        return this.inbox.closed;
    }

    close(): void {
        this.inbox.socket.close(1000, "The test is done.");
    }
}

/** Reports the attempt done, by default with every todo succeeded with nothing to say. Output documents and files need the store, or a `transfer` that says they went to the client directly. */
export async function done(poolId: string, workerKey: string, offer: JobOffer, results: TodoResult[] = offer.todos.map(() => ({ output: null, files: [], error: null })), transfer: TransferRecord | null = null): Promise<Job> {
    return expectJson<Job>(200, "POST", `/pools/${poolId}/jobs/${offer.id}/done`, workerKey, { attempt: offer.attempt, result: { todos: results }, record: { ...record, transfer } });
}
