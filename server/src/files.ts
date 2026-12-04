// Files by sha256, in R2 (DESIGN.md, "Files"). The Cloudflare Worker serves these routes itself. The bytes are stored
// once, under their hash, but each pool holds its own files: whether a pool has a file is answered for that pool only,
// and reading one needs a key of a pool that holds it.
//
//   HEAD /pools/{pool}/files/{sha256}                       any key of the pool: 200 with the size, or 404
//   GET  /pools/{pool}/files/{sha256}                       any key of the pool: the bytes, or a Range of them; with ?redirect=1, a redirect to a presigned R2 link when the server can sign one
//   POST /pools/{pool}/files                                any key of the pool: { sha256, size } → an upload plan, unless the pool holds the file
//   PUT  /pools/{pool}/files/{sha256}?token=…               the plan's one part, through the Cloudflare Worker: no key, the token is in it
//   PUT  /pools/{pool}/files/{sha256}/parts/{n}?token=…     a part of a multipart upload, through the Cloudflare Worker
//   POST /pools/{pool}/files/{sha256}/complete?token=…      the end of a plan: R2 checks the bytes are there, and the pool holds the file
//
// A pool lacking a file gets an upload plan even when R2 has the bytes for another pool: the upload proves the caller
// has them. With R2 credentials (R2_ACCOUNT_ID, R2_ACCESS_KEY_ID, R2_SECRET_ACCESS_KEY), the plan's links are presigned
// R2 links, and the bytes don't pass through the Cloudflare Worker; without them (as under `wrangler dev`), they point
// at the Cloudflare Worker, which streams the bytes into R2. A file up to a size goes in one request, and R2 checks its
// sha256; a bigger one goes in parts, whose whole sha256 R2 can't check: a worker checks every file it downloads.

import type { Sha256, UploadPart, UploadPlan, UploadResponse } from "@taiverns/shared";
import { allow, bearer } from "./auth";
import type { DirectoryObject } from "./directory-object";
import type { Env } from "./env";
import { BoardError, errorResponse, json, refusal } from "./errors";
import type { PoolObject } from "./pool-object";
import { base64Sha256, type R2Credentials, r2Presign } from "./presign";
import { isSha256, parseCompleteUpload, parseUpload, readJson } from "./validate";

/** The most a request body may weigh to go through the Cloudflare Worker. */
export const maxWorkerBodyBytes = 100 * 1000 * 1000;

export function fileKey(sha256: Sha256): string {
    return `files/${sha256}`;
}

export interface FileSettings {
    /** Null: links point at the Cloudflare Worker. */
    r2: R2Credentials | null;
    /** A file up to this size goes in one request. */
    singleMaxBytes: number;
    /** A bigger one goes in parts of this size, but for the last. */
    partBytes: number;
}

const mib = 1024 * 1024;

/** The settings from the Cloudflare Worker's variables and secrets. UPLOAD_SINGLE_MAX_BYTES and UPLOAD_PART_BYTES override the sizes. */
export function fileSettings(env: Env): FileSettings {
    const r2 = env.R2_ACCOUNT_ID && env.R2_ACCESS_KEY_ID && env.R2_SECRET_ACCESS_KEY ? { accountId: env.R2_ACCOUNT_ID, accessKeyId: env.R2_ACCESS_KEY_ID, secretAccessKey: env.R2_SECRET_ACCESS_KEY, bucket: env.R2_BUCKET ?? "taiverns-files" } : null;
    // R2 takes up to 5 GiB in one request; the Cloudflare Worker, 100 MB.
    const singleMaxBytes = bytes(env.UPLOAD_SINGLE_MAX_BYTES) ?? (r2 === null ? maxWorkerBodyBytes : 5 * 1024 * mib);
    const partBytes = bytes(env.UPLOAD_PART_BYTES) ?? (r2 === null ? 64 * mib : 256 * mib);
    return { r2, singleMaxBytes, partBytes };
}

export interface FileServices {
    files: R2Bucket;
    directory: DurableObjectStub<DirectoryObject>;
    pool: DurableObjectStub<PoolObject>;
    settings: FileSettings;
    now: () => Date;
}

/** Serves `/pools/{pool}/files`, `/pools/{pool}/files/{sha256}` and below; `sha256` is null for the first, and `rest` holds what follows it. */
export async function handleFiles(request: Request, poolId: string, sha256: string | null, rest: string[], services: FileServices): Promise<Response> {
    try {
        return await route(request, poolId, sha256, rest, services);
    } catch (error) {
        return refusal(error);
    }
}

async function route(request: Request, poolId: string, sha256: string | null, rest: string[], services: FileServices): Promise<Response> {
    const url = new URL(request.url);
    const method = request.method;
    const notFound = () => errorResponse("notFound", `There is no ${method} ${url.pathname}.`);

    if (sha256 === null) return method === "POST" ? plan(request, poolId, services) : notFound();
    if (!isSha256(sha256)) throw new BoardError("invalid", "A file is named by its sha256: 64 lowercase hex digits.");
    const token = url.searchParams.get("token");

    if (rest.length === 0 && method === "PUT") return uploadSingle(request, poolId, sha256, token, services);
    if (rest.length === 2 && rest[0] === "parts" && method === "PUT") return uploadPart(request, poolId, sha256, rest[1]!, token, services);
    if (rest.length === 1 && rest[0] === "complete" && method === "POST") return complete(request, poolId, sha256, token, services);
    if (rest.length === 0 && (method === "HEAD" || method === "GET")) return read(request, poolId, sha256, services);
    return notFound();
}

/** Answers a request to upload with a plan: one request, or parts. */
async function plan(request: Request, poolId: string, { files, directory, pool, settings, now }: FileServices): Promise<Response> {
    const authorization = await directory.authorize(bearer(request), poolId);
    if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
    const principal = allow(authorization.principal, "client", "worker", "account", "admin");
    const { sha256, size } = parseUpload(await readJson(request));
    if (await pool.holdsFile(sha256)) return json({ sha256, exists: true, upload: null } satisfies UploadResponse);

    // A link lasts an hour, or as long as the bytes take at 1 MB/s, up to the week a presigned link may last.
    const lifetimeMs = Math.min(Math.max(60 * 60 * 1000, size / 1000), 7 * 24 * 60 * 60 * 1000);
    const expiresSeconds = lifetimeMs / 1000;
    const base = new URL(`/pools/${encodeURIComponent(poolId)}/files/${sha256}`, request.url);
    const withToken = (path: string, token: string) => {
        const link = new URL(base.pathname + path, base);
        link.searchParams.set("token", token);
        return link.toString();
    };
    const octets = { "Content-Type": "application/octet-stream" };

    if (size <= settings.singleMaxBytes) {
        const method = settings.r2 === null ? "single" : "presigned";
        const { token, expiresAt } = await pool.createUpload({ accountId: principal.accountId, sha256, size, lifetimeMs, method, objectKey: fileKey(sha256), multipartId: null, partBytes: null });
        const part: UploadPart =
            settings.r2 === null
                ? { method: "PUT", url: withToken("", token), headers: octets, offset: 0, length: size }
                : { method: "PUT", url: await r2Presign(settings.r2, "PUT", fileKey(sha256), { headers: { "x-amz-checksum-sha256": base64Sha256(sha256) }, expiresSeconds, now: now() }), headers: { ...octets, "x-amz-checksum-sha256": base64Sha256(sha256) }, offset: 0, length: size };
        const upload: UploadPlan = { parts: [part], complete: method === "single" ? null : { method: "POST", url: withToken("/complete", token), headers: {} }, expiresAt: new Date(expiresAt).toISOString() };
        return json({ sha256, exists: false, upload } satisfies UploadResponse);
    }

    // In parts. Bytes R2 already holds for another pool are not overwritten by ones it can't check: these go aside, and are dropped once complete.
    const partBytes = Math.max(settings.r2 === null ? Math.min(settings.partBytes, maxWorkerBodyBytes) : settings.partBytes, Math.ceil(size / 10_000));
    const objectKey = (await files.head(fileKey(sha256))) === null ? fileKey(sha256) : `uploads/${crypto.randomUUID()}`;
    const multipart = await files.createMultipartUpload(objectKey);
    const { token, expiresAt } = await pool.createUpload({ accountId: principal.accountId, sha256, size, lifetimeMs, method: "multipart", objectKey, multipartId: multipart.uploadId, partBytes });
    const parts: UploadPart[] = [];
    for (let number = 1, offset = 0; offset < size; number++, offset += partBytes) {
        const length = Math.min(partBytes, size - offset);
        const url = settings.r2 === null ? withToken(`/parts/${number}`, token) : await r2Presign(settings.r2, "PUT", objectKey, { query: { partNumber: String(number), uploadId: multipart.uploadId }, expiresSeconds, now: now() });
        parts.push({ method: "PUT", url, headers: octets, offset, length });
    }
    const upload: UploadPlan = { parts, complete: { method: "POST", url: withToken("/complete", token), headers: { "Content-Type": "application/json" } }, expiresAt: new Date(expiresAt).toISOString() };
    return json({ sha256, exists: false, upload } satisfies UploadResponse);
}

/** A plan's link carries no key, so the pool's existence is checked with the directory before the pool's board is touched: otherwise a made-up pool id would open a board, storage and all. A made-up pool is refused as a made-up token is, so that nobody learns which pools exist. */
async function allowed(poolId: string, sha256: Sha256, token: string | null, { directory, pool }: FileServices) {
    const upload = token === null || !(await directory.poolExists(poolId)) ? null : await pool.checkUpload(token, sha256);
    if (upload === null) throw new BoardError("unauthorized", "The upload link is unknown, for another file or pool, or expired: ask for a new one with POST /pools/{pool}/files.");
    return upload;
}

function contentLength(request: Request, expected: number): void {
    const length = request.headers.get("Content-Length");
    if (length === null) throw new BoardError("lengthRequired", "Send the bytes with a Content-Length.");
    if (Number(length) !== expected) throw new BoardError("invalid", `The link is for ${expected} bytes, not ${length}.`);
}

/** The one request of a small file's plan, through the Cloudflare Worker. R2 checks the bytes' sha256 as it stores them, and the pool holds the file at once. */
async function uploadSingle(request: Request, poolId: string, sha256: Sha256, token: string | null, services: FileServices): Promise<Response> {
    const upload = await allowed(poolId, sha256, token, services);
    if (upload.method !== "single") throw new BoardError("unauthorized", "This upload link is for another kind of upload.");
    contentLength(request, upload.size);
    try {
        await services.files.put(fileKey(sha256), request.body, { sha256 });
    } catch (error) {
        if (error instanceof Error && /sha-?256|checksum|digest/i.test(error.message)) throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}.`);
        throw error;
    }
    await services.pool.addFile(sha256, upload.size);
    return json({ sha256, size: upload.size }, 201);
}

/** A part of a multipart upload, through the Cloudflare Worker. Its response carries the part's ETag, for the complete. */
async function uploadPart(request: Request, poolId: string, sha256: Sha256, numberText: string, token: string | null, services: FileServices): Promise<Response> {
    const upload = await allowed(poolId, sha256, token, services);
    if (upload.method !== "multipart" || upload.multipartId === null || upload.partBytes === null) throw new BoardError("unauthorized", "This upload link is for another kind of upload.");
    const number = Number(numberText);
    const count = Math.ceil(upload.size / upload.partBytes);
    if (!Number.isInteger(number) || number < 1 || number > count) throw new BoardError("invalid", `The upload has parts 1 to ${count}.`);
    contentLength(request, Math.min(upload.partBytes, upload.size - (number - 1) * upload.partBytes));
    const part = await services.files.resumeMultipartUpload(upload.objectKey, upload.multipartId).uploadPart(number, request.body!);
    return new Response(JSON.stringify({ partNumber: part.partNumber, etag: part.etag }), { status: 200, headers: { "Content-Type": "application/json; charset=utf-8", ETag: part.etag } });
}

/** Ends a plan sent to R2 or in parts: the object must be in R2, of the size asked for, before the pool holds the file. */
async function complete(request: Request, poolId: string, sha256: Sha256, token: string | null, services: FileServices): Promise<Response> {
    const upload = await allowed(poolId, sha256, token, services);
    const { files, pool } = services;
    if (upload.method === "presigned") {
        const object = await files.head(upload.objectKey);
        if (object === null) throw new BoardError("missingFiles", "R2 has no bytes for the upload yet: send the part first.");
        const checksum = object.checksums.sha256;
        if (object.size !== upload.size || (checksum !== undefined && [...new Uint8Array(checksum)].map((byte) => byte.toString(16).padStart(2, "0")).join("") !== sha256)) {
            await files.delete(upload.objectKey);
            throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}, or the size ${upload.size}.`);
        }
    } else if (upload.method === "multipart" && upload.multipartId !== null) {
        const { parts } = parseCompleteUpload(await readJson(request));
        const multipart = files.resumeMultipartUpload(upload.objectKey, upload.multipartId);
        let object: R2Object;
        try {
            object = await multipart.complete([...parts].sort((a, b) => a.partNumber - b.partNumber));
        } catch (error) {
            throw new BoardError("invalid", `R2 couldn't put the parts together: ${error instanceof Error ? error.message : String(error)}`);
        }
        if (object.size !== upload.size) {
            await files.delete(upload.objectKey);
            throw new BoardError("invalid", `The parts make ${object.size} bytes, not ${upload.size}.`);
        }
        if (upload.objectKey !== fileKey(sha256)) await files.delete(upload.objectKey);
    } else {
        throw new BoardError("invalid", "This upload ends with its one request: it has nothing to complete.");
    }
    await pool.addFile(sha256, upload.size);
    await pool.finishUpload(token!);
    return json({ sha256, size: upload.size }, 201);
}

/** HEAD and GET, with a Range to resume a download, or a redirect to a presigned R2 link for one who asks. */
async function read(request: Request, poolId: string, sha256: Sha256, { files, directory, pool, settings, now }: FileServices): Promise<Response> {
    const authorization = await directory.authorize(bearer(request), poolId);
    if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
    const missing = errorResponse("notFound", `The pool holds no file ${sha256}.`);
    if (!(await pool.holdsFile(sha256))) return missing;
    const head = await files.head(fileKey(sha256));
    if (head === null) return missing;
    const headers: Record<string, string> = { "Content-Type": "application/octet-stream", ETag: `"${sha256}"`, "Accept-Ranges": "bytes", "Cache-Control": "private, max-age=31536000, immutable" };

    if (request.method === "GET" && settings.r2 !== null && new URL(request.url).searchParams.get("redirect") === "1") {
        const link = await r2Presign(settings.r2, "GET", fileKey(sha256), { expiresSeconds: 60 * 60, now: now() });
        return new Response(null, { status: 302, headers: { Location: link, "Cache-Control": "no-store" } });
    }

    const range = parseRange(request.headers.get("Range"), head.size);
    if (range === "unsatisfiable") return new Response(null, { status: 416, headers: { "Content-Range": `bytes */${head.size}` } });
    if (request.method === "HEAD") return new Response(null, { headers: { ...headers, "Content-Length": String(head.size) } });
    if (range === null) {
        const object = await files.get(fileKey(sha256));
        if (object === null) return missing;
        return new Response(object.body, { headers: { ...headers, "Content-Length": String(head.size) } });
    }
    const object = await files.get(fileKey(sha256), { range });
    if (object === null) return missing;
    return new Response(object.body, { status: 206, headers: { ...headers, "Content-Length": String(range.length), "Content-Range": `bytes ${range.offset}-${range.offset + range.length - 1}/${head.size}` } });
}

/** One range of bytes, as `bytes=start-` or `bytes=start-end`; null for none or one this doesn't read, which gets the whole file. */
function parseRange(header: string | null, size: number): { offset: number; length: number } | "unsatisfiable" | null {
    const match = header === null ? null : /^bytes=(\d+)-(\d*)$/.exec(header.trim());
    if (match === null) return null;
    const start = Number(match[1]);
    const end = match[2] === "" ? size - 1 : Math.min(Number(match[2]), size - 1);
    if (start >= size || end < start) return "unsatisfiable";
    return { offset: start, length: end - start + 1 };
}

function bytes(value: string | undefined): number | null {
    const parsed = Number(value);
    return value !== undefined && value !== "" && Number.isInteger(parsed) && parsed > 0 ? parsed : null;
}
