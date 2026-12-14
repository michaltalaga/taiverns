// Files by sha256 (DESIGN.md, "Files"): hashed as they are read, never held whole; uploaded by the server's plan, in one
// request or in parts, straight to the pool's store; downloaded a try at a time, each going on from where the last broke
// off with a Range, and checked against their hash before they take their name, as is a file that came directly from a
// worker into the loot folder.

import { createHash } from "node:crypto";
import { openAsBlob } from "node:fs";
import { copyFile as copy, type FileHandle, mkdir, open, readFile as readBytes, rename, rm, stat } from "node:fs/promises";
import { basename, dirname } from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import type { CompleteUploadRequest, Sha256, UploadPart, UploadRequest, UploadResponse } from "@taiverns/shared";
import { type Api, refusal, TaivernsError, throwIfRefused } from "./api";

/** A file to send: a path on this machine or a `file:` URL, both read as they are sent; or bytes already in memory. */
export type FileInput = string | URL | Blob | Uint8Array;

/** How many times a part of an upload is tried, when the network or the store fails it. */
export const partAttempts = 3;

/** The file as a Blob, which reads a file on disk only as it is used, a slice at a time. */
export async function openFile(file: FileInput): Promise<Blob> {
    if (typeof file === "string" || file instanceof URL) return openAsBlob(file);
    if (file instanceof Blob) return file;
    return new Blob([file as Uint8Array<ArrayBuffer>]);
}

/** A name for the file, for what a person reads. */
export function nameOf(file: FileInput): string | null {
    if (typeof file === "string") return basename(file);
    if (file instanceof URL) return basename(fileURLToPath(file));
    return file instanceof File ? file.name : null;
}

/** The sha256 of a stream of bytes, as 64 lowercase hex digits, read a chunk at a time. */
export async function sha256OfStream(stream: AsyncIterable<Uint8Array>, signal?: AbortSignal): Promise<Sha256> {
    const hash = createHash("sha256");
    for await (const chunk of stream) {
        signal?.throwIfAborted();
        hash.update(chunk);
    }
    return hash.digest("hex");
}

/** The sha256 of a file, read a chunk at a time, so that a file of tens of GB is never held in memory. */
export async function sha256Of(file: FileInput, signal?: AbortSignal): Promise<Sha256> {
    return sha256OfStream((await openFile(file)).stream(), signal);
}

/**
 * Uploads a file to the pool by its sha256, unless the pool holds it already, following the server's plan: each part,
 * in order, tried again when the network or the store fails it, then the call that completes the plan, if it has one.
 * Only that call names the parts by their ETags, so only then are they needed, and only for a store that puts the
 * parts together by them (`UploadPlan.etags`). Returns whether the bytes went.
 */
export async function uploadFile(api: Api, file: Blob, sha256: Sha256, signal?: AbortSignal): Promise<boolean> {
    const asked = await api.send<UploadResponse>("POST", api.poolPath("/files"), { sha256, size: file.size } satisfies UploadRequest, signal);
    const plan = asked.upload;
    if (plan === null) return false;
    const sent: CompleteUploadRequest["parts"] = [];
    for (const [index, part] of plan.parts.entries()) {
        const etag = await withAttempts(() => sendPart(api.fetch, part, file, signal), signal);
        if (plan.complete === null) continue;
        if (etag === null && plan.etags !== false) throw new Error(`${new URL(part.url).host} took part ${index + 1} of ${sha256} but gave no ETag, which the upload is completed with.`);
        sent.push({ partNumber: index + 1, etag: etag ?? "" });
    }
    if (plan.complete !== null) {
        const response = await api.fetch(plan.complete.url, { method: plan.complete.method, headers: { "Content-Type": "application/json", ...plan.complete.headers }, body: JSON.stringify({ parts: sent } satisfies CompleteUploadRequest), signal });
        await throwIfRefused(response);
        await response.body?.cancel();
    }
    return true;
}

/** Sends one part's bytes, with no key, as the plan says; returns the ETag its response showed, or null when it showed none. */
async function sendPart(fetch: typeof globalThis.fetch, part: UploadPart, file: Blob, signal: AbortSignal | undefined): Promise<string | null> {
    const response = await fetch(part.url, { method: part.method, headers: part.headers, body: file.slice(part.offset, part.offset + part.length), signal });
    const text = await response.text();
    if (!response.ok) throw refusal(response.status, text);
    return response.headers.get("ETag");
}

/** Runs `send` up to `partAttempts` times, while it fails in a way another try may mend: the network, or a store that was busy or broke (5xx, 429). */
async function withAttempts<T>(send: () => Promise<T>, signal: AbortSignal | undefined): Promise<T> {
    for (let attempt = 1; ; attempt++) {
        try {
            return await send();
        } catch (error) {
            const mendable = error instanceof TaivernsError ? error.status >= 500 || error.status === 429 : error instanceof TypeError;
            if (!mendable || attempt >= partAttempts || signal?.aborted === true) throw error;
        }
    }
}

/** What a download asks for: its request, made anew for each try, with a Range to resume from when given. A link that has expired since the last try is so asked for again. */
export type DownloadRequest = (headers: Record<string, string>) => [URL | string, RequestInit];

/**
 * How a download outlasts a network that breaks, as the .NET client's `DownloadRetries` does. Each try goes on from the
 * bytes already held. A try that brings nothing for `stallAfterMs` is taken as broken, as is one whose connection fails or
 * whose server answers 5xx, 408 or 429. Another try follows a broken one after a wait that doubles from `firstWaitMs` up
 * to `longestWaitMs`, and the download is given up after `tries` tries in a row that brought nothing: a try that brought
 * bytes starts the count again. Any other refusal, a disk that fails, or bytes without the hash end it at once.
 */
export interface DownloadRetries {
    readonly tries: number;
    readonly stallAfterMs: number;
    readonly firstWaitMs: number;
    readonly longestWaitMs: number;
}

/** Ten tries, with about two and a half minutes of waits between them in all, and a minute of silence taken as a break. */
export const defaultDownloadRetries: DownloadRetries = { tries: 10, stallAfterMs: 60_000, firstWaitMs: 1000, longestWaitMs: 30_000 };

/** The wait before the next try, in milliseconds, after `silent` tries in a row that brought nothing (at least 1). */
export function waitAfter(retries: DownloadRetries, silent: number): number {
    return Math.min(retries.longestWaitMs, retries.firstWaitMs * 2 ** (Math.max(silent, 1) - 1));
}

/** A download's options: the signal that stops it, who hears how many bytes are held as they come, and how it is tried again. */
export interface DownloadOptions {
    signal?: AbortSignal;
    onProgress?: (bytes: number) => void;
    retries?: DownloadRetries;
}

/** Where a download's bytes go, a try at a time: a partial file, memory, or a hash. */
interface Sink {
    /** How many bytes it holds, which the next try goes on from. */
    held(): Promise<number> | number;
    /** Readies it for a try: to go on from what it holds when `resumed`, else to start over. */
    begin(resumed: boolean): Promise<void> | void;
    write(chunk: Uint8Array): Promise<void> | void;
    /** Ends a try, whole or broken. */
    end(): Promise<void> | void;
}

/** Fetches what `request` asks for into `sink`, a try at a time, as `options.retries` says (`defaultDownloadRetries` when left out). A server that ignores the Range starts it over. */
async function fetchInto(fetch: typeof globalThis.fetch, request: DownloadRequest, sink: Sink, options: DownloadOptions): Promise<void> {
    const { signal, onProgress } = options;
    const retries = options.retries ?? defaultDownloadRetries;
    for (let silent = 0; ; ) {
        const before = await sink.held();
        const stall = new AbortController();
        let timer = setTimeout(() => stall.abort(), retries.stallAfterMs);
        // Whether the try waits on the network, where a failure is a broken connection, worth another try, and not on the disk.
        let network = true;
        try {
            const [url, init] = request(before > 0 ? { Range: `bytes=${before}-` } : {});
            const response = await fetch(url, { ...init, signal: signal === undefined ? stall.signal : AbortSignal.any([signal, stall.signal]) });
            // A Range past the end: the sink holds all there is, and the hash says whether it is right.
            if (response.status === 416) {
                await response.body?.cancel();
                return;
            }
            await throwIfRefused(response);
            const resumed = before > 0 && response.status === 206;
            const reader = response.body?.getReader();
            network = false;
            await sink.begin(resumed);
            try {
                let written = resumed ? before : 0;
                for (;;) {
                    network = true;
                    const next = await read(reader);
                    network = false;
                    if (next === null) break;
                    clearTimeout(timer);
                    timer = setTimeout(() => stall.abort(), retries.stallAfterMs);
                    await sink.write(next);
                    written += next.length;
                    onProgress?.(written);
                }
            } finally {
                await sink.end();
            }
            return;
        } catch (error) {
            const broken = stall.signal.aborted || (network && error instanceof TypeError) || (error instanceof TaivernsError && (error.status >= 500 || error.status === 408 || error.status === 429));
            if (signal?.aborted === true || !broken) throw error;
            silent = (await sink.held()) > before ? 0 : silent + 1;
            if (silent >= retries.tries) throw stall.signal.aborted ? new Error(`The download stalled: nothing came for ${retries.stallAfterMs / 1000} s, ${retries.tries} tries in a row.`) : error;
            await sleep(waitAfter(retries, silent), undefined, { signal });
        } finally {
            clearTimeout(timer);
        }
    }
}

/** The next chunk of a body, or null at its end or with no body. */
async function read(reader: ReadableStreamDefaultReader<Uint8Array> | undefined): Promise<Uint8Array | null> {
    if (reader === undefined) return null;
    const next = await reader.read();
    return next.done ? null : next.value;
}

/** A partial file on disk, added to when a try goes on from it. */
function fileSink(partial: string): Sink {
    let file: FileHandle | null = null;
    return {
        held: async () => (await stat(partial).catch(() => null))?.size ?? 0,
        begin: async (resumed) => {
            file = await open(partial, resumed ? "a" : "w");
        },
        write: async (chunk) => {
            await file?.write(chunk);
        },
        end: async () => {
            await file?.close();
            file = null;
        },
    };
}

/** Bytes held in memory. */
function memorySink(): Sink & { bytes(): Uint8Array } {
    let chunks: Uint8Array[] = [];
    let size = 0;
    return {
        held: () => size,
        begin: (resumed) => {
            if (resumed) return;
            chunks = [];
            size = 0;
        },
        write: (chunk) => {
            chunks.push(chunk);
            size += chunk.length;
        },
        end: () => {},
        bytes: () => new Uint8Array(Buffer.concat(chunks)),
    };
}

/** The sha256 of the bytes, which keeps none of them. */
function hashSink(): Sink & { digest(): Sha256 } {
    let hash = createHash("sha256");
    let size = 0;
    return {
        held: () => size,
        begin: (resumed) => {
            if (resumed) return;
            hash = createHash("sha256");
            size = 0;
        },
        write: (chunk) => {
            hash.update(chunk);
            size += chunk.length;
        },
        end: () => {},
        digest: () => hash.digest("hex"),
    };
}

/**
 * Downloads a file by its sha256 into `destination`: into "name.partial" beside it first, a try at a time, each going on
 * from where an earlier one broke off with a Range (`DownloadRetries`), even in an earlier run; and checked against the
 * hash before it takes its name. Bytes that don't have the hash are deleted. `onProgress` hears how many bytes are on disk.
 */
export async function downloadFile(fetch: typeof globalThis.fetch, request: DownloadRequest, sha256: Sha256, destination: string, options: DownloadOptions = {}): Promise<void> {
    await mkdir(dirname(destination), { recursive: true });
    const partial = `${destination}.partial`;
    await fetchInto(fetch, request, fileSink(partial), options);
    await takeName(partial, sha256, destination, options.signal);
}

/** Fetches a whole file by its sha256 into memory, a try at a time as `downloadFile` does, and checks its hash. For small files: a big one goes to disk with `downloadFile`. */
export async function fetchFile(fetch: typeof globalThis.fetch, request: DownloadRequest, sha256: Sha256, options: DownloadOptions = {}): Promise<Uint8Array> {
    const sink = memorySink();
    await fetchInto(fetch, request, sink, options);
    return checked(sink.bytes(), sha256);
}

/** The sha256 of what `request` asks for, hashed as it comes, a try at a time as `downloadFile` does, and none of it kept. */
export async function fetchSha256(fetch: typeof globalThis.fetch, request: DownloadRequest, options: DownloadOptions = {}): Promise<Sha256> {
    const sink = hashSink();
    await fetchInto(fetch, request, sink, options);
    return sink.digest();
}

/** Copies a file on this machine, such as one that came into the loot folder, into `destination`, and checks its sha256 before it takes its name. */
export async function copyFile(source: string, sha256: Sha256, destination: string, signal?: AbortSignal): Promise<void> {
    await mkdir(dirname(destination), { recursive: true });
    const partial = `${destination}.partial`;
    await copy(source, partial);
    await takeName(partial, sha256, destination, signal);
}

/** Gives the partial file the destination's name if it has the sha256; deletes it if it hasn't. */
async function takeName(partial: string, sha256: Sha256, destination: string, signal: AbortSignal | undefined): Promise<void> {
    const actual = (await stat(partial).catch(() => null)) === null ? null : await sha256Of(partial, signal);
    if (actual !== sha256) {
        await rm(partial, { force: true });
        throw new Error(`The file downloaded as ${sha256} has ${actual === null ? "no bytes" : `the sha256 ${actual}`}.`);
    }
    await rename(partial, destination);
}

/** Reads a whole file by its sha256 from disk into memory, such as one that came into the loot folder, and checks its hash. */
export async function readFile(path: string, sha256: Sha256): Promise<Uint8Array> {
    return checked(new Uint8Array(await readBytes(path)), sha256);
}

/** The bytes, if they have the sha256. */
function checked(bytes: Uint8Array, sha256: Sha256): Uint8Array {
    const actual = createHash("sha256").update(bytes).digest("hex");
    if (actual !== sha256) throw new Error(`The file read as ${sha256} has the sha256 ${actual}.`);
    return bytes;
}
