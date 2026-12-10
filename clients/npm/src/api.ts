// One key's calls to one pool of a server: JSON over HTTP, and WebSockets. Errors come back as the server said them.

import type { ErrorResponse, Job } from "@taiverns/shared";

/** The server, or a bucket an upload went to, refused a call: its HTTP status, the server's error code ("notFound", "forbidden", …) and its message. */
export class TaivernsError extends Error {
    override readonly name = "TaivernsError";

    /**
     * @param status The HTTP status.
     * @param code The server's error code; null when the answer wasn't the server's, such as a bucket's.
     */
    constructor(readonly status: number, readonly code: string | null, message: string) {
        super(message);
    }
}

/** The job failed or was cancelled: `job` says how, in `state` and `error`, which also says why the server cancelled a job (`clientAway`). */
export class JobFailedError extends Error {
    override readonly name = "JobFailedError";

    constructor(readonly job: Job) {
        super(job.state !== "cancelled" ? `The job ${job.id} failed: ${job.error?.message ?? "no reason given"}` : job.error === null ? `The job ${job.id} was cancelled.` : `The job ${job.id} was cancelled: ${job.error.message}`);
    }
}

/** What every call takes: a signal that stops it. */
export interface CallOptions {
    signal?: AbortSignal;
}

/** A WebSocket as the client uses it: Node's own, or another that takes headers as `new WebSocket(url, { headers })` does. */
export interface WebSocketLike {
    binaryType: string;
    addEventListener(type: "open" | "close" | "error" | "message", listener: (event: { data?: unknown }) => void, options?: { once?: boolean }): void;
    send(data: string): void;
    close(code?: number, reason?: string): void;
}

export type WebSocketConstructor = new (url: string, init: { headers: Record<string, string> }) => WebSocketLike;

/** Throws the refusal a response carries, unless it succeeded. The body is read either way when it failed. */
export async function throwIfRefused(response: Response): Promise<void> {
    if (response.ok) return;
    throw refusal(response.status, await response.text().catch(() => ""));
}

/** The server's error, from its JSON; or a bucket's, from the first `<Message>` of its XML; or the text itself. */
export function refusal(status: number, text: string): TaivernsError {
    try {
        const { error } = JSON.parse(text) as Partial<ErrorResponse>;
        if (typeof error?.code === "string" && typeof error.message === "string") return new TaivernsError(status, error.code, error.message);
    } catch {
        // Not the server's JSON: a bucket answers in XML, a proxy in anything.
    }
    const message = /<Message>([^<]*)<\/Message>/.exec(text)?.[1] ?? text.slice(0, 500);
    return new TaivernsError(status, null, message === "" ? `HTTP ${status}` : message);
}

export class Api {
    constructor(readonly server: URL, readonly pool: string, private readonly key: string, readonly fetch: typeof globalThis.fetch, private readonly WebSocket: WebSocketConstructor | undefined) {}

    /** A path under the pool, such as `/pools/my-pool/jobs`. */
    poolPath(rest = ""): string {
        return `/pools/${encodeURIComponent(this.pool)}${rest}`;
    }

    url(path: string): URL {
        return new URL(path, this.server);
    }

    /** The key, as the server reads it. */
    authorization(): Record<string, string> {
        return { Authorization: `Bearer ${this.key}` };
    }

    /** A JSON call to the server, with the key. */
    async send<T>(method: string, path: string, body: unknown, signal: AbortSignal | undefined): Promise<T> {
        const headers = body === undefined ? this.authorization() : { ...this.authorization(), "Content-Type": "application/json" };
        const response = await this.fetch(this.url(path), { method, headers, body: body === undefined ? undefined : JSON.stringify(body), signal });
        await throwIfRefused(response);
        return (await response.json()) as T;
    }

    /** Opens a WebSocket to the server, with the key, once it is open. Its messages are kept from the start, so none is missed. */
    async connect(path: string, signal: AbortSignal | undefined): Promise<Messages> {
        const WebSocket = this.WebSocket ?? (globalThis.WebSocket as unknown as WebSocketConstructor | undefined);
        if (WebSocket === undefined) throw new Error("This runtime has no WebSocket: run on Node 26 or newer, or give the client one that takes headers (its WebSocket option).");
        const url = this.url(path);
        url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
        signal?.throwIfAborted();
        const socket = new WebSocket(url.toString(), { headers: this.authorization() });
        const messages = new Messages(socket);
        let abort = () => {};
        try {
            await new Promise<void>((resolve, reject) => {
                abort = () => {
                    reject(signal!.reason);
                    socket.close();
                };
                signal?.addEventListener("abort", abort, { once: true });
                socket.addEventListener("open", () => resolve(), { once: true });
                // A refused socket fires "error", and "close" only on some runtimes: Node 22's waits for the server to drop the
                // connection. Closing it here would only fire "error" again there, so it is left alone.
                const refused = () => reject(new Error(`The server refused the WebSocket ${path}, or couldn't be reached.`));
                socket.addEventListener("error", refused, { once: true });
                socket.addEventListener("close", refused, { once: true });
            });
        } finally {
            signal?.removeEventListener("abort", abort);
        }
        return messages;
    }
}

/** A WebSocket's text messages, taken one at a time, in order: null once it has closed. */
export class Messages {
    private readonly received: string[] = [];
    private waiter: ((text: string | null) => void) | null = null;
    private closed = false;

    constructor(readonly socket: WebSocketLike) {
        socket.binaryType = "arraybuffer";
        socket.addEventListener("message", ({ data }) => this.push(typeof data === "string" ? data : new TextDecoder().decode(data as ArrayBuffer)));
        // An error ends the messages too: not every runtime follows it with "close".
        for (const type of ["close", "error"] as const) socket.addEventListener(type, () => this.end());
    }

    private end(): void {
        this.closed = true;
        this.waiter?.(null);
        this.waiter = null;
    }

    private push(text: string): void {
        if (this.waiter === null) this.received.push(text);
        else {
            this.waiter(text);
            this.waiter = null;
        }
    }

    /** The next message; null once the socket has closed and every message before was taken. A signal that aborts closes the socket. */
    next(signal: AbortSignal | undefined): Promise<string | null> {
        const text = this.received.shift();
        if (text !== undefined) return Promise.resolve(text);
        if (this.closed) return Promise.resolve(null);
        signal?.throwIfAborted();
        return new Promise((resolve, reject) => {
            const abort = () => {
                this.waiter = null;
                this.close();
                reject(signal!.reason);
            };
            signal?.addEventListener("abort", abort, { once: true });
            this.waiter = (received) => {
                signal?.removeEventListener("abort", abort);
                resolve(received);
            };
        });
    }

    close(): void {
        this.socket.close(1000);
    }
}
