// The file protocol on a direct connection: strictly one request at a time, the worker asking and the client answering.
// Files are named by their sha256 and sent in binary messages of at most 16 KiB; whoever receives one writes it beside
// where it goes and checks its size and hash before it takes its name.
//
//   get, an input from the client:  worker {"get":"<sha256>"}            client {"size":<bytes>} and the bytes, or {"error":"…"}
//   put, loot to the client:        worker {"put":"<sha256>","size":<bytes>} and the bytes      client {"ok":true}, or {"error":"…"}

import { createHash, randomUUID } from "node:crypto";
import { createReadStream } from "node:fs";
import { type FileHandle, mkdir, open, rename, rm, stat } from "node:fs/promises";
import { dirname, join } from "node:path";
import { DirectPathError, DirectProtocolError, DirectRefusedError } from "./errors";

/** Which way the bytes go: on one network, both ends of the path being host candidates; otherwise through a router, as the internet sees them. */
export type DirectPath = "local" | "internet";

/** A message on the data channel: text (UTF-8 JSON in the file protocol) or bytes. */
export type Message = string | Uint8Array;

/** What the file protocol runs on: the data channel, its messages in order, and its end. */
export interface Channel {
    /** The path, as it was when the channel opened. */
    readonly path: DirectPath;
    /** Whether the channel has ended, from either side. */
    readonly isClosed: boolean;
    /** The next message; null once the channel has ended and every message received before was read. */
    receive(): Promise<Message | null>;
    /** Sends text; resolves once the layer below took it, which is how the sender waits for the network. */
    sendText(text: string): Promise<void>;
    /** Sends bytes, never none; resolves as `sendText` does. */
    sendBinary(bytes: Uint8Array): Promise<void>;
    /** Ends the channel, once, whoever calls it. */
    close(reason?: unknown): Promise<void>;
}

/** The most bytes one binary message carries. */
export const maxMessageBytes = 16 * 1024;

/** A file the client can give the worker: how many bytes it holds, and those bytes, read anew each time they are asked for. */
export interface DirectSource {
    size: number;
    open(): AsyncIterable<Uint8Array>;
}

const isSha256 = (value: unknown): value is string => typeof value === "string" && /^[0-9a-f]{64}$/.test(value);
const isSize = (value: unknown): value is number => typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
const messageOf = (error: unknown) => (error instanceof Error ? error.message : String(error));
const exists = (path: string) => stat(path).then(() => true, () => false);

/** A file's bytes as they came off the link: their sha256, and the first write that failed, if one did (the rest weren't written). */
interface Received {
    sha256: string;
    failure: Error | null;
}

/** An open direct connection between a worker and a client, and the file protocol on it. */
export class DirectConnection {
    private turn: Promise<unknown> = Promise.resolve();

    constructor(private readonly link: Channel) {}

    /** Which way the bytes go: `local` on one network, `internet` through a router. */
    get path(): DirectPath {
        return this.link.path;
    }

    /**
     * The worker's: gets the input `sha256` from the client into `destination`, checked against its hash. A
     * DirectRefusedError when the client has no such file; nothing is left behind when the bytes don't check out.
     */
    async get(sha256: string, destination: string, signal?: AbortSignal): Promise<void> {
        if (!isSha256(sha256)) throw new Error(`"${sha256}" is not a sha256 of 64 lowercase hex digits.`);
        return this.request(signal, async () => {
            await this.link.sendText(JSON.stringify({ get: sha256 }));
            const answer = await this.receiveJson("answered a get with");
            if (typeof answer.error === "string") throw new DirectRefusedError(answer.error);
            if (!isSize(answer.size)) throw this.broken(`answered a get with ${JSON.stringify(answer)}`);
            await mkdir(dirname(destination), { recursive: true });
            const partial = `${destination}.${randomUUID()}.partial`;
            const file = await open(partial, "w");
            let placed = false;
            try {
                const received = await this.receiveBytes(answer.size, file);
                await file.close();
                if (received.failure !== null) throw received.failure;
                if (received.sha256 !== sha256) throw new Error(`The file received as ${sha256} has the sha256 ${received.sha256}.`);
                await rename(partial, destination);
                placed = true;
            } finally {
                if (!placed) {
                    await file.close().catch(() => {});
                    await rm(partial, { force: true });
                }
            }
        });
    }

    /**
     * The worker's: puts the loot `sha256`, the `size` bytes of the file `source`, into the client's loot folder. Done only
     * when the client says it checked and kept them; a DirectRefusedError with its reason when it didn't.
     */
    async put(sha256: string, size: number, source: string, signal?: AbortSignal): Promise<void> {
        if (!isSha256(sha256)) throw new Error(`"${sha256}" is not a sha256 of 64 lowercase hex digits.`);
        return this.request(signal, async () => {
            const held = (await stat(source)).size;
            if (held !== size) throw new Error(`${source} holds ${held} bytes, not the ${size} the put names.`);
            await this.link.sendText(JSON.stringify({ put: sha256, size }));
            await this.sendBytes(size, createReadStream(source, { highWaterMark: maxMessageBytes }), source);
            const answer = await this.receiveJson("answered a put with");
            if (answer.ok === true) return;
            if (typeof answer.error === "string") throw new DirectRefusedError(answer.error);
            throw this.broken(`answered a put with ${JSON.stringify(answer)}`);
        });
    }

    /**
     * The client's: answers the worker's requests until the connection ends, from either side: gives the inputs
     * `inputs` names (null for a file it doesn't have for this quest), and takes loot into `lootFolder`, each file as
     * `<lootFolder>/<sha256>` once its bytes check out. Rejects when aborted, when the worker breaks the protocol, or when
     * a source fails in the middle of its bytes; the connection is closed then.
     */
    async serve(inputs: (sha256: string) => DirectSource | null, lootFolder: string, signal?: AbortSignal): Promise<void> {
        signal?.throwIfAborted();
        const onAbort = () => void this.link.close(signal?.reason);
        signal?.addEventListener("abort", onAbort, { once: true });
        try {
            for (let message = await this.link.receive(); message !== null; message = await this.link.receive()) {
                const request = this.jsonOf(message, "asked");
                if (typeof request.get === "string") await this.give(request.get, inputs);
                else if (typeof request.put === "string" && isSize(request.size)) await this.take(request.put, request.size, lootFolder);
                else await this.link.sendText(JSON.stringify({ error: `${JSON.stringify(request)} is no request this side knows.` }));
            }
        } catch (error) {
            if (signal?.aborted === true) throw signal.reason;
            // The connection ending in the middle of a request is its end, like any other.
            if (!(error instanceof DirectPathError) || !this.link.isClosed) throw error;
        } finally {
            signal?.removeEventListener("abort", onAbort);
        }
        signal?.throwIfAborted();
    }

    /** Closes the connection, whichever side calls it; the other side's requests and serve end. */
    close(): Promise<void> {
        return this.link.close();
    }

    /** Runs a request once the ones before it are done. An abort in the middle of one closes the connection, which can't go on from there. */
    private request<T>(signal: AbortSignal | undefined, work: () => Promise<T>): Promise<T> {
        const turn = this.turn.then(async () => {
            signal?.throwIfAborted();
            if (this.link.isClosed) throw new DirectPathError("The direct connection is closed.");
            const onAbort = () => void this.link.close(signal?.reason);
            signal?.addEventListener("abort", onAbort, { once: true });
            try {
                return await work();
            } catch (error) {
                throw signal?.aborted === true ? signal.reason : error;
            } finally {
                signal?.removeEventListener("abort", onAbort);
            }
        });
        this.turn = turn.catch(() => {});
        return turn;
    }

    /** Gives the client's input `sha256` to the worker: its size, then its bytes; or why it can't. */
    private async give(sha256: string, inputs: (sha256: string) => DirectSource | null): Promise<void> {
        let source: DirectSource | null;
        try {
            source = isSha256(sha256) ? inputs(sha256) : null;
        } catch (error) {
            await this.link.sendText(JSON.stringify({ error: `The file ${sha256} can't be given: ${messageOf(error)}` }));
            return;
        }
        if (source === null) {
            await this.link.sendText(JSON.stringify({ error: `There is no file ${sha256} for this quest here.` }));
            return;
        }
        if (!isSize(source.size)) throw new Error(`The source of ${sha256} says it holds ${source.size} bytes.`);
        await this.link.sendText(JSON.stringify({ size: source.size }));
        await this.sendBytes(source.size, source.open(), `The source of ${sha256}`);
    }

    /** Takes loot from the worker into the loot folder, read to its end whatever happens, and says whether it was kept. */
    private async take(sha256: string, size: number, lootFolder: string): Promise<void> {
        const target = isSha256(sha256) ? join(lootFolder, sha256) : null;
        let problem: string | null = target === null ? `"${sha256}" is not a sha256 of 64 lowercase hex digits.` : null;
        // A file already there stays; the bytes are still read and checked.
        const kept = target !== null && (await exists(target));
        let partial: string | null = null;
        let file: FileHandle | null = null;
        try {
            if (target !== null && !kept) {
                try {
                    await mkdir(lootFolder, { recursive: true });
                    partial = join(lootFolder, `${sha256}.${randomUUID()}.partial`);
                    file = await open(partial, "w");
                } catch (error) {
                    problem = `The loot can't be written: ${messageOf(error)}`;
                }
            }
            const received = await this.receiveBytes(size, file);
            await file?.close();
            file = null;
            if (problem === null && received.failure !== null) problem = `The loot can't be written: ${received.failure.message}`;
            if (problem === null && received.sha256 !== sha256) problem = `The file sent as ${sha256} has the sha256 ${received.sha256}.`;
            if (problem === null && partial !== null && target !== null) {
                try {
                    await rename(partial, target);
                    partial = null;
                } catch (error) {
                    problem = `The loot can't be written: ${messageOf(error)}`;
                }
            }
        } finally {
            await file?.close().catch(() => {});
            if (partial !== null) await rm(partial, { force: true }).catch(() => {});
        }
        await this.link.sendText(JSON.stringify(problem === null ? { ok: true } : { error: problem }));
    }

    /**
     * Sends exactly `size` bytes from `chunks`, at most `maxMessageBytes` a message, each once SCTP took the one before.
     * Stopping in the middle of a file leaves the protocol nowhere to go: a source that fails, or gives more or fewer bytes
     * than it said, closes the connection.
     */
    private async sendBytes(size: number, chunks: AsyncIterable<Uint8Array>, name: string): Promise<void> {
        try {
            let sent = 0;
            for await (const chunk of chunks) {
                for (let offset = 0; offset < chunk.length; offset += maxMessageBytes) {
                    const piece = chunk.subarray(offset, offset + maxMessageBytes);
                    if (sent + piece.length > size) throw new Error(`${name} gave more than the ${size} bytes it was said to hold.`);
                    await this.link.sendBinary(piece);
                    sent += piece.length;
                }
            }
            if (sent !== size) throw new Error(`${name} gave ${sent} of the ${size} bytes it was said to hold.`);
        } catch (error) {
            await this.link.close(error);
            throw error;
        }
    }

    /** Reads the `size` bytes of a file off the link, hashing them, and writes them to `file` until a write fails. */
    private async receiveBytes(size: number, file: FileHandle | null): Promise<Received> {
        const hash = createHash("sha256");
        let failure: Error | null = null;
        for (let received = 0; received < size; ) {
            const message = await this.link.receive();
            if (message === null) throw new DirectPathError("The direct connection closed in the middle of a file.");
            if (typeof message === "string") throw this.broken(`sent text in the middle of a file: ${message}`);
            if (received + message.length > size) throw this.broken(`sent more than the ${size} bytes of a file`);
            hash.update(message);
            received += message.length;
            if (file !== null && failure === null) {
                try {
                    await file.write(message);
                } catch (error) {
                    failure = error instanceof Error ? error : new Error(String(error));
                }
            }
        }
        return { sha256: hash.digest("hex"), failure };
    }

    private async receiveJson(what: string): Promise<Record<string, unknown>> {
        const message = await this.link.receive();
        if (message === null) throw new DirectPathError("The direct connection closed before the other side answered.");
        return this.jsonOf(message, what);
    }

    private jsonOf(message: Message, what: string): Record<string, unknown> {
        if (typeof message !== "string") throw this.broken(`${what} bytes`);
        let value: unknown = null;
        try {
            value = JSON.parse(message);
        } catch {}
        if (typeof value !== "object" || value === null || Array.isArray(value)) throw this.broken(`${what} ${message}`);
        return value as Record<string, unknown>;
    }

    /** The other side broke the protocol: the connection can't go on, and closes. */
    private broken(what: string): DirectProtocolError {
        const error = new DirectProtocolError(`The other side broke the file protocol: it ${what}.`);
        void this.link.close(error);
        return error;
    }
}
