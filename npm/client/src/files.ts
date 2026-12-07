// Files by sha256 (DESIGN.md, "Files"): hashed as they are read, never held whole; uploaded by the server's plan, in one
// request or in parts, to the server or straight to the pool's bucket, the same either way; downloaded with a Range to
// resume, and checked against their hash before they take their name.

import { createHash } from "node:crypto";
import { openAsBlob } from "node:fs";
import { mkdir, open, rename, rm, stat } from "node:fs/promises";
import { basename, dirname } from "node:path";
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
 * tried again when the network or the store fails it, then the call that completes the plan, if it has one. Only that
 * call names the parts by their ETags, so only then are they needed. Returns whether the bytes went.
 */
export async function uploadFile(api: Api, file: Blob, sha256: Sha256, signal?: AbortSignal): Promise<boolean> {
    const asked = await api.send<UploadResponse>("POST", api.poolPath("/files"), { sha256, size: file.size } satisfies UploadRequest, signal);
    const plan = asked.upload;
    if (plan === null) return false;
    const sent: CompleteUploadRequest["parts"] = [];
    for (const [index, part] of plan.parts.entries()) {
        const etag = await withAttempts(() => sendPart(api.fetch, part, file, signal), signal);
        if (plan.complete === null) continue;
        if (etag === null) throw new Error(`${new URL(part.url).host} took part ${index + 1} of ${sha256} but gave no ETag, which the upload is completed with.`);
        sent.push({ partNumber: index + 1, etag });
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
    return response.headers.get("ETag") ?? etagOf(text);
}

/** The server's own part responses carry the ETag in their JSON too. */
function etagOf(text: string): string | null {
    try {
        const etag = (JSON.parse(text) as { etag?: unknown }).etag;
        return typeof etag === "string" && etag !== "" ? etag : null;
    } catch {
        return null;
    }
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

/** What a download asks for: its request, made anew for each try, with a Range to resume from when given. */
export type DownloadRequest = (headers: Record<string, string>) => [URL | string, RequestInit];

/**
 * Downloads a file by its sha256 into `destination`: into "name.partial" beside it first, resumed from where an earlier try
 * broke off with a Range (a server that ignores it starts it over), and checked against the hash before it takes its name.
 * Bytes that don't have the hash are deleted. `onProgress` hears how many bytes are on disk as they come.
 */
export async function downloadFile(fetch: typeof globalThis.fetch, request: DownloadRequest, sha256: Sha256, destination: string, options: { signal?: AbortSignal; onProgress?: (bytes: number) => void } = {}): Promise<void> {
    const { signal, onProgress } = options;
    await mkdir(dirname(destination), { recursive: true });
    const partial = `${destination}.partial`;
    const from = (await stat(partial).catch(() => null))?.size ?? 0;
    const [url, init] = request(from > 0 ? { Range: `bytes=${from}-` } : {});
    const response = await fetch(url, { ...init, signal });
    // A Range past the end: the partial file holds all there is, and its hash says whether it is right.
    if (response.status === 416) await response.body?.cancel();
    else {
        await throwIfRefused(response);
        const resumed = from > 0 && response.status === 206;
        const target = await open(partial, resumed ? "a" : "w");
        try {
            let written = resumed ? from : 0;
            for await (const chunk of response.body ?? []) {
                await target.write(chunk);
                written += chunk.length;
                onProgress?.(written);
            }
        } finally {
            await target.close();
        }
    }
    const actual = (await stat(partial).catch(() => null)) === null ? null : await sha256Of(partial, signal);
    if (actual !== sha256) {
        await rm(partial, { force: true });
        throw new Error(`The file downloaded as ${sha256} has ${actual === null ? "no bytes" : `the sha256 ${actual}`}.`);
    }
    await rename(partial, destination);
}

/** Reads a whole file by its sha256 into memory, and checks its hash. For small files: a big one goes to disk with `downloadFile`. */
export async function readFile(response: Response, sha256: Sha256): Promise<Uint8Array> {
    await throwIfRefused(response);
    const bytes = new Uint8Array(await response.arrayBuffer());
    const actual = createHash("sha256").update(bytes).digest("hex");
    if (actual !== sha256) throw new Error(`The file read as ${sha256} has the sha256 ${actual}.`);
    return bytes;
}
