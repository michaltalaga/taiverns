// Uploading a file to a tAIvern's store, as `taiverns model add-local` does (DESIGN.md, "Files"): ask the server for a
// plan, which says the tAIvern holds the file already or gives the requests to send it with, in one request or in parts;
// send each part's bytes as the plan says, then, if the plan has one, the call that completes it.

import type { CompleteUploadRequest, Sha256, UploadPart, UploadPlan, UploadResponse } from "@taiverns/shared";

/** Why a part didn't go; `retry` when trying it again may succeed: the network, or a server that failed. */
export class TransferError extends Error {
    constructor(message: string, readonly retry: boolean) {
        super(message);
        this.name = "TransferError";
    }
}

/** How the bytes travel: the server's calls, and sending a part's bytes to wherever the plan points. */
export interface UploadTransport {
    /** `POST /pools/{pool}/files`: whether the tAIvern holds the file, or how to send it. */
    ask(sha256: Sha256, size: number): Promise<UploadResponse>;
    /** Sends one part's bytes, telling `progress` how many have gone; returns the ETag the response showed, or null when it showed none. */
    send(part: UploadPart, bytes: Blob, progress: (sentBytes: number) => void, signal: AbortSignal | null): Promise<string | null>;
    /** Ends a plan that has a call to complete it. */
    complete(complete: NonNullable<UploadPlan["complete"]>, body: CompleteUploadRequest): Promise<void>;
}

/** How many times a part is tried, as the .NET client does. */
export const partAttempts = 3;

/**
 * Uploads a file unless the tAIvern holds it already; returns whether its bytes went. Parts go one after another, each
 * tried again when the network or the server failed it; `progress` hears how many of the file's bytes have gone. Only a
 * plan with a call to complete it needs each part's ETag, which that call names the parts by.
 */
export async function uploadFile(file: Blob, sha256: Sha256, transport: UploadTransport, progress: (sentBytes: number) => void, signal: AbortSignal | null = null): Promise<boolean> {
    const asked = await transport.ask(sha256, file.size);
    if (asked.upload === null) return false;
    const plan = asked.upload;
    const sent: CompleteUploadRequest["parts"] = [];
    let before = 0;
    for (const [index, part] of plan.parts.entries()) {
        const bytes = file.slice(part.offset, part.offset + part.length);
        for (let attempt = 1; ; attempt++) {
            signal?.throwIfAborted();
            try {
                const etag = await transport.send(part, bytes, (partBytes) => progress(before + Math.min(partBytes, part.length)), signal);
                if (plan.complete !== null) {
                    if (etag === null) throw new TransferError(`${hostOf(part.url)} took the bytes but didn't show this page their ETag: ${corsAdvice}`, false);
                    sent.push({ partNumber: index + 1, etag });
                }
                break;
            } catch (error) {
                if (!(error instanceof TransferError && error.retry && attempt < partAttempts) || signal?.aborted === true) throw error;
            }
        }
        before += part.length;
        progress(before);
    }
    if (plan.complete !== null) await transport.complete(plan.complete, { parts: sent });
    return true;
}

/**
 * Sends a part with XMLHttpRequest, which, unlike fetch, says how far an upload has got. The part's link may point at
 * the server, or straight at the tAIvern's bucket: a bucket answers a page of another site only if its CORS rules let
 * it, which the browser reports as a failed request with no status.
 */
export function sendWithXhr(part: UploadPart, bytes: Blob, progress: (sentBytes: number) => void, signal: AbortSignal | null): Promise<string | null> {
    return new Promise((resolve, reject) => {
        const xhr = new XMLHttpRequest();
        xhr.open(part.method, part.url);
        for (const [name, value] of Object.entries(part.headers)) xhr.setRequestHeader(name, value);
        xhr.upload.onprogress = (event) => progress(event.loaded);
        const abort = () => xhr.abort();
        signal?.addEventListener("abort", abort);
        const settle = () => signal?.removeEventListener("abort", abort);
        xhr.onload = () => {
            settle();
            if (xhr.status >= 200 && xhr.status < 300) return resolve(xhr.getResponseHeader("ETag") ?? etagOf(xhr.responseText));
            reject(new TransferError(`${hostOf(part.url)} refused the bytes (${xhr.status}): ${refusalOf(xhr.responseText)}`, xhr.status >= 500 || xhr.status === 429));
        };
        xhr.onerror = () => {
            settle();
            const elsewhere = new URL(part.url, window.location.href).origin !== window.location.origin;
            reject(new TransferError(elsewhere ? `${hostOf(part.url)} couldn't be reached, or refused this page: ${corsAdvice}` : "The server couldn't be reached.", true));
        };
        xhr.onabort = () => {
            settle();
            reject(signal?.reason ?? new DOMException("The upload was stopped.", "AbortError"));
        };
        xhr.send(bytes);
    });
}

/** What a bucket must allow for this page to send it files. */
const corsAdvice = "its CORS rules must allow PUT from this site, with the headers content-type and x-amz-checksum-sha256, and expose ETag.";

/** A bucket's CORS rule that lets the dashboard at `origin` upload to it, in the JSON form R2's and S3's settings take. */
export function corsRule(origin: string): unknown {
    return [{ AllowedOrigins: [origin], AllowedMethods: ["PUT"], AllowedHeaders: ["content-type", "x-amz-checksum-sha256"], ExposeHeaders: ["ETag"], MaxAgeSeconds: 3600 }];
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

/** The server's message, or the first of a bucket's XML answer. */
function refusalOf(text: string): string {
    try {
        const message = (JSON.parse(text) as { error?: { message?: unknown } }).error?.message;
        if (typeof message === "string") return message;
    } catch {
        // A bucket answers in XML.
    }
    return /<Message>([^<]*)<\/Message>/.exec(text)?.[1] ?? (text.slice(0, 200) || "no reason given");
}

/** A part's host; a link to the server itself may be relative, to this page. */
function hostOf(url: string): string {
    return new URL(url, globalThis.location?.href).host;
}
