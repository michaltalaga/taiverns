// Fakes for the unit tests: a server that answers fetch from handlers, and WebSockets that play scripted messages.

import type { Job, JobSummary } from "@taiverns/shared";
import type { WebSocketConstructor, WebSocketLike } from "../src/api";

/** A request as the fake server saw it, its body read. */
export interface Seen {
    method: string;
    url: URL;
    headers: Headers;
    body: Uint8Array;
}

export type Handler = (request: Seen) => Response | Promise<Response>;

/** A fetch that hands each request to `handle`, after recording it in `seen`. A handler may throw, as the network does. */
export function fakeFetch(handle: Handler): { fetch: typeof globalThis.fetch; seen: Seen[] } {
    const seen: Seen[] = [];
    const fetch = async (input: string | URL | Request, init?: RequestInit) => {
        const request = new Request(input, init);
        const recorded = { method: request.method, url: new URL(request.url), headers: request.headers, body: new Uint8Array(await request.arrayBuffer()) };
        seen.push(recorded);
        return handle(recorded);
    };
    return { fetch: fetch as typeof globalThis.fetch, seen };
}

export function json(body: unknown, status = 200, headers: Record<string, string> = {}): Response {
    return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json", ...headers } });
}

/** Made-up bytes, different for each seed. */
export function bytesOf(size: number, seed = 1): Uint8Array<ArrayBuffer> {
    const bytes = new Uint8Array(size);
    for (let index = 0; index < size; index++) bytes[index] = (index * 31 + seed * 7 + (index >> 8)) & 0xff;
    return bytes;
}

/** The sha256 by WebCrypto, apart from the client's own hashing. */
export async function webCryptoSha256(bytes: Uint8Array): Promise<string> {
    const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes as Uint8Array<ArrayBuffer>));
    return Array.from(digest, (byte) => byte.toString(16).padStart(2, "0")).join("");
}

/** A job as the server would send it, in a given state. */
export function jobIn(state: Job["state"], changes: Partial<Job> = {}): Job {
    return {
        id: "job-1",
        pool: "my-pool",
        accountId: "account-1",
        keyId: "key-1",
        kind: "test.echo",
        todos: [{ input: null, files: [] }],
        model: null,
        modelVersion: null,
        requirements: {},
        priority: { class: "batch", value: 0 },
        timeoutSeconds: null,
        maxAttempts: 3,
        idempotencyKey: null,
        tags: [],
        clientAwaySeconds: null,
        state,
        worker: null,
        leaseExpiresAt: null,
        progress: null,
        result: null,
        error: null,
        waiting: null,
        attempts: [],
        createdAt: "2026-12-07T10:00:00.000Z",
        updatedAt: "2026-12-07T10:00:00.000Z",
        startedAt: null,
        endedAt: null,
        keptUntil: null,
        ...changes,
    };
}

/** A job as a list of jobs gives it, in a given state. */
export function summaryIn(state: Job["state"], changes: Partial<JobSummary> = {}): JobSummary {
    const { id, accountId, keyId, kind, model, modelVersion, requirements, priority, tags, worker, maxAttempts, progress, error, waiting, createdAt, updatedAt, startedAt, endedAt } = jobIn(state);
    return { id, accountId, keyId, kind, model, modelVersion, requirements, priority, tags, todoCount: 1, state, worker, lastWorker: null, attemptCount: 0, maxAttempts, progress, error, waiting, createdAt, updatedAt, startedAt, endedAt, ...changes };
}

/**
 * WebSockets that each play one script: the messages it sends once open, then a close, unless `keepOpen`: then it stays
 * open until the client closes it. A script of null refuses the connection, as a server does that answers the upgrade
 * with an error: an error, then a close. "error only" refuses it as Node 22's WebSocket shows it: an error and no close.
 * Closing one that hasn't opened fails it, as a WebSocket does: an error, then a close unless it is "error only".
 */
export class ScriptedSockets {
    readonly opened: { url: string; headers: Record<string, string> }[] = [];
    /** What the client sent on each socket, in the order they were opened, each message read as JSON. */
    readonly sent: unknown[][] = [];
    /** How many open sockets the client closed itself. */
    closedByClient = 0;
    private readonly scripts: (string[] | null | "error only")[];

    constructor(scripts: (unknown[] | null | "error only")[], private readonly keepOpen = false) {
        this.scripts = scripts.map((script) => (script === null || script === "error only" ? script : script.map((message) => JSON.stringify(message))));
    }

    /** The constructor to give the client, typed as the client takes it: a class of its own has no type a declaration can name. */
    get WebSocket(): WebSocketConstructor {
        const sockets = this;
        return class implements WebSocketLike {
            binaryType = "blob";
            private readonly listeners = new Map<string, { listener: (event: { data?: unknown }) => void; once: boolean }[]>();
            private state: "connecting" | "open" | "closed" = "connecting";
            private readonly script: string[] | null | "error only";
            private readonly sent: unknown[] = [];

            constructor(url: string, init: { headers: Record<string, string> }) {
                sockets.opened.push({ url, headers: init.headers });
                sockets.sent.push(this.sent);
                const script = sockets.scripts.shift();
                if (script === undefined) throw new Error("No script is left for another WebSocket.");
                this.script = script;
                setTimeout(() => {
                    if (this.state === "closed") return;
                    if (script === null || script === "error only") {
                        this.fail();
                        return;
                    }
                    this.state = "open";
                    this.emit("open", {});
                    // The script plays once the client has had its turn to say what it follows.
                    setTimeout(() => {
                        if (this.state !== "open") return;
                        for (const data of script) this.emit("message", { data });
                        if (sockets.keepOpen) return;
                        this.state = "closed";
                        this.emit("close", {});
                    }, 0);
                }, 0);
            }

            addEventListener(type: string, listener: (event: { data?: unknown }) => void, options?: { once?: boolean }): void {
                this.listeners.set(type, [...(this.listeners.get(type) ?? []), { listener, once: options?.once ?? false }]);
            }

            send(text: string): void {
                if (this.state !== "open") throw new Error("The socket isn't open.");
                this.sent.push(JSON.parse(text));
            }

            close(): void {
                if (this.state === "connecting") this.fail();
                else if (this.state === "open") {
                    sockets.closedByClient++;
                    this.state = "closed";
                    this.emit("close", {});
                }
            }

            /** Node 22's stays connecting when it fails, so that closing it fails it again. */
            private fail(): void {
                if (this.script !== "error only") this.state = "closed";
                this.emit("error", {});
                if (this.script !== "error only") this.emit("close", {});
            }

            private emit(type: string, event: { data?: unknown }): void {
                const listeners = this.listeners.get(type) ?? [];
                this.listeners.set(type, listeners.filter(({ once }) => !once));
                for (const { listener } of listeners) listener(event);
            }
        };
    }
}
