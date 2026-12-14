// The bucket a pool's owner connected (CONTEXT.md, decision 36): any S3-compatible store, Cloudflare R2's or another's,
// reached through its S3 API with nothing but fetch. Every request, the server's own and the links it hands out, is
// signed in the query (presign.ts), so the one signing path serves both.
//
// What the bucket checks: an upload in one request signs x-amz-checksum-sha256, and R2 (like S3, and MinIO) refuses
// bytes that don't match it. A store that ignored the header would keep them; the complete then checks the size only, as
// it does for every upload in parts, whose whole sha256 no store can check, and every worker checks the sha256 of every
// file it downloads.

import type { Sha256 } from "@taiverns/shared";
import { BoardError } from "./errors";
import { type FileLinks, type FileStore, sha256OfBytes, type StoredObject, type UploadOverrides, type UploadSizes } from "./file-store";
import { base64Sha256, hexSha256, type PresignRequest, type S3Credentials, s3Presign } from "./presign";

export type FetchLike = (request: Request) => Promise<Response>;

/** How long the server's own requests to a bucket are signed for. */
const requestSeconds = 60;

/** How long connecting a store waits for each of its answers. */
export const probeTimeoutMs = 10_000;

const mib = 1024 * 1024;

export class S3Store implements FileStore {
    readonly links: FileLinks;
    readonly partETags = true;
    readonly requestsPerDelete = 1;

    constructor(private readonly credentials: S3Credentials, private readonly fetcher: FetchLike, private readonly now: () => Date) {
        this.links = {
            singlePut: async (key, sha256, _size, expiresSeconds) => {
                const headers = { "x-amz-checksum-sha256": base64Sha256(sha256) };
                return { url: await s3Presign(credentials, "PUT", key, { headers, expiresSeconds, now: now() }), headers };
            },
            partPut: async (key, uploadId, part, _size, expiresSeconds) => ({ url: await s3Presign(credentials, "PUT", key, { query: { partNumber: String(part.number), uploadId }, expiresSeconds, now: now() }), headers: {} }),
            get: (key, expiresSeconds) => s3Presign(credentials, "GET", key, { expiresSeconds, now: now() }),
        };
    }

    /** A bucket takes up to 5 GiB in one request, and at most 10,000 parts: a part grows past 256 MiB for a file that needs it. */
    uploadSizes(size: number, overrides: UploadOverrides): UploadSizes {
        return { singleMaxBytes: overrides.singleMaxBytes ?? 5 * 1024 * mib, partBytes: Math.max(overrides.partBytes ?? 256 * mib, Math.ceil(size / 10_000)) };
    }

    async head(key: string): Promise<StoredObject | null> {
        const response = await this.send("HEAD", key, { signed: { "x-amz-checksum-mode": "ENABLED" } });
        await drain(response);
        if (response.status === 404) return null;
        if (!response.ok) throw this.refusal("look the object up", response, null);
        const checksum = response.headers.get("x-amz-checksum-sha256");
        // A checksum of an object uploaded in parts is a checksum of its parts' ("…-3"), not of its bytes.
        return { size: Number(response.headers.get("Content-Length")), sha256: checksum !== null && /^[A-Za-z0-9+/]{43}=$/.test(checksum) ? hexSha256(checksum) : null };
    }

    async put(key: string, body: ReadableStream | null, sha256: Sha256, size: number): Promise<void> {
        const response = await this.send("PUT", key, { signed: { "x-amz-checksum-sha256": base64Sha256(sha256) }, body: body === null ? new Uint8Array(0) : sized(body, size) });
        if (response.ok) return drain(response);
        const error = await s3Error(response);
        if (response.status === 400 && /digest|checksum/i.test(`${error?.code} ${error?.message}`)) throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}.`);
        throw this.refusal("store the bytes", response, error);
    }

    async get(key: string, range: { offset: number; length: number } | null): Promise<{ body: ReadableStream } | null> {
        const response = await this.send("GET", key, { unsigned: range === null ? {} : { Range: `bytes=${range.offset}-${range.offset + range.length - 1}` } });
        if (response.status === 404) return drain(response).then(() => null);
        if (!response.ok || response.body === null) throw this.refusal("send the bytes", response, await s3Error(response));
        return { body: response.body };
    }

    async delete(key: string): Promise<void> {
        const response = await this.send("DELETE", key, {});
        if (response.ok || response.status === 404) return drain(response);
        throw this.refusal("delete the object", response, await s3Error(response));
    }

    async createUpload(key: string, _size?: number): Promise<string> {
        const response = await this.send("POST", key, { query: { uploads: "" } });
        const text = await response.text();
        const uploadId = response.ok ? xmlText("UploadId", text) : null;
        if (uploadId === null) throw this.refusal("start an upload in parts", response, parseS3Error(text));
        return uploadId;
    }

    /** Stores one part, of `size` bytes, and returns its ETag, which the complete names it by. The server sends none itself: the tests check the bucket's side with it. */
    async uploadPart(key: string, uploadId: string, partNumber: number, body: ReadableStream, size: number): Promise<string> {
        const response = await this.send("PUT", key, { query: { partNumber: String(partNumber), uploadId }, body: sized(body, size) });
        if (!response.ok) throw this.refusal(`store part ${partNumber}`, response, await s3Error(response));
        await drain(response);
        return unquoted(response.headers.get("ETag") ?? "");
    }

    async completeUpload(key: string, uploadId: string, parts: { partNumber: number; etag: string }[]): Promise<number> {
        const xml = `<CompleteMultipartUpload>${parts.map((part) => `<Part><PartNumber>${part.partNumber}</PartNumber><ETag>"${escapeXml(unquoted(part.etag))}"</ETag></Part>`).join("")}</CompleteMultipartUpload>`;
        const response = await this.send("POST", key, { query: { uploadId }, unsigned: { "Content-Type": "application/xml" }, body: xml });
        // S3 may answer 200 and only then fail, with an error in the body.
        const error = parseS3Error(await response.text());
        if (response.status >= 500) throw this.refusal("put the parts together", response, error);
        if (!response.ok || error !== null) throw new BoardError("invalid", `The store couldn't put the parts together: ${describe(error) ?? `HTTP ${response.status}`}.`);
        const object = await this.head(key);
        if (object === null) throw new BoardError("storeUnreachable", `The bucket ${this.credentials.bucket} at ${this.credentials.endpoint} put the parts together, but has no object for them.`);
        return object.size;
    }

    async abortUpload(key: string, uploadId: string): Promise<void> {
        const response = await this.send("DELETE", key, { query: { uploadId } });
        if (response.ok || response.status === 404) return drain(response);
        throw this.refusal("abort an upload in parts", response, await s3Error(response));
    }

    async list(prefix: string): Promise<string[]> {
        const response = await this.send("GET", "", { query: { "list-type": "2", prefix } });
        const text = await response.text();
        if (!response.ok) throw this.refusal(`list the objects under ${prefix}`, response, parseS3Error(text));
        return [...text.matchAll(/<Contents>[\s\S]*?<\/Contents>/g)].map((contents) => xmlText("Key", contents[0])).filter((key) => key !== null);
    }

    /** One request to the bucket, signed for a minute. Headers in `signed` are part of the signature; those in `unsigned` aren't. */
    private async send(method: PresignRequest["method"], key: string, options: { query?: Record<string, string>; signed?: Record<string, string>; unsigned?: Record<string, string>; body?: BodyInit }): Promise<Response> {
        const url = await s3Presign(this.credentials, method, key, { query: options.query, headers: options.signed, expiresSeconds: requestSeconds, now: this.now() });
        try {
            return await this.fetcher(new Request(url, { method, headers: { ...options.signed, ...options.unsigned }, body: options.body }));
        } catch (error) {
            throw new BoardError("storeUnreachable", `Couldn't reach the bucket ${this.credentials.bucket} at ${this.credentials.endpoint}: ${error instanceof Error ? error.message : String(error)}`);
        }
    }

    private refusal(step: string, response: Response, error: S3Error | null): BoardError {
        const detail = describe(error);
        return new BoardError("storeUnreachable", `The bucket ${this.credentials.bucket} at ${this.credentials.endpoint} refused to ${step}: HTTP ${response.status}${detail === null ? "" : `, ${detail}`}.`);
    }
}

/**
 * Checks that a bucket can be a pool's store before it is connected: puts one small object in it, with the checksum
 * every upload in one request sends, and deletes it again. A wrong endpoint, bucket or key, or a key that can't write or
 * delete, is a BoardError "storeUnreachable" naming what the bucket answered.
 */
export async function probeStore(credentials: S3Credentials, fetcher: FetchLike, now: () => Date): Promise<void> {
    await probe(new S3Store(credentials, (request) => fetcher(new Request(request, { signal: AbortSignal.timeout(probeTimeoutMs) })), now));
}

/** Puts one small object in the store, with the checksum every upload in one request sends, and deletes it again: a store that refuses either is a BoardError "storeUnreachable". */
export async function probe(store: FileStore): Promise<void> {
    const bytes = new TextEncoder().encode("tAIverns checks that it can store objects here, and deletes this one at once.\n");
    const key = `probes/${crypto.randomUUID()}`;
    await store.put(key, new Blob([bytes]).stream(), await sha256OfBytes(bytes), bytes.length);
    await store.delete(key);
}

interface S3Error {
    code: string | null;
    message: string | null;
}

/** The text of the first `<tag>` in an S3 answer, its XML escapes undone; null when it has none. */
export function xmlText(tag: string, xml: string): string | null {
    const match = new RegExp(`<${tag}>([^<]*)</${tag}>`).exec(xml);
    return match === null ? null : match[1]!.replace(/&(lt|gt|quot|apos|#39|amp);/g, (_, name: string) => ({ lt: "<", gt: ">", quot: '"', apos: "'", "#39": "'", amp: "&" })[name]!);
}

function parseS3Error(xml: string): S3Error | null {
    if (!/<Error>/.test(xml)) return null;
    return { code: xmlText("Code", xml), message: xmlText("Message", xml) };
}

async function s3Error(response: Response): Promise<S3Error | null> {
    return parseS3Error(await response.text());
}

function describe(error: S3Error | null): string | null {
    if (error === null || (error.code === null && error.message === null)) return null;
    const message = error.message === null ? null : error.message.length > 200 ? `${error.message.slice(0, 200)}…` : error.message;
    return [error.code, message].filter((part) => part !== null).join(": ");
}

/** A body of a known size: a stream the Cloudflare Worker sends with a Content-Length, as S3 needs. */
function sized(body: ReadableStream, size: number): ReadableStream {
    const fixed = new FixedLengthStream(size);
    body.pipeTo(fixed.writable).catch(() => {
        // The request fails with the stream; its error is the one that counts.
    });
    return fixed.readable;
}

async function drain(response: Response): Promise<void> {
    await response.body?.cancel();
}

function unquoted(etag: string): string {
    return etag.replace(/^"|"$/g, "");
}

function escapeXml(text: string): string {
    return text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}
