// Files by sha256, in the pool's store (DESIGN.md, "Files"). The Cloudflare Worker serves these routes itself. Each pool
// holds its own files: whether a pool has a file is answered for that pool only, and reading one needs a key of a pool
// that holds it.
//
//   HEAD /pools/{pool}/files/{sha256}                       any key of the pool: 200 with the size, or 404
//   GET  /pools/{pool}/files/{sha256}                       any key of the pool: the bytes, or a Range of them; with ?redirect=1, a redirect to a presigned link when the store signs them
//   POST /pools/{pool}/files                                any key of the pool: { sha256, size } → an upload plan, unless the pool holds the file
//   PUT  /pools/{pool}/files/{sha256}?token=…               the plan's one part, through the Cloudflare Worker: no key, the token is in it
//   PUT  /pools/{pool}/files/{sha256}/parts/{n}?token=…     a part of a multipart upload, through the Cloudflare Worker
//   POST /pools/{pool}/files/{sha256}/complete?token=…      the end of a plan: the store has the bytes, and the pool holds the file
//
// The store is the bucket the pool's owner connected (s3-store.ts), whose links are presigned, so the bytes don't pass
// through the Cloudflare Worker; or, while the pool has none, the server's own bucket (file-store.ts), whose links point
// at the Cloudflare Worker, which streams the bytes into it. A file up to a size goes in one request, and the store checks
// its sha256; a bigger one goes in parts, whose whole sha256 no store can check: a worker checks every file it downloads.
// A pool lacking a file gets an upload plan even when the store has the bytes for another pool: the upload proves the
// caller has them.

import type { Sha256, UploadPart, UploadPlan, UploadResponse } from "@taiverns/shared";
import { allow, bearer } from "./auth";
import type { DirectoryObject } from "./directory-object";
import type { Env } from "./env";
import { BoardError, errorResponse, json, refusal } from "./errors";
import type { FileStore } from "./file-store";
import type { PoolObject } from "./pool-object";
import { isSha256, parseCompleteUpload, parseUpload, readJson } from "./validate";

/** The most a request body may weigh to go through the Cloudflare Worker. */
export const maxWorkerBodyBytes = 100 * 1000 * 1000;

export function fileKey(sha256: Sha256): string {
    return `files/${sha256}`;
}

/** Sizes from the Cloudflare Worker's variables, UPLOAD_SINGLE_MAX_BYTES and UPLOAD_PART_BYTES, over the store's own; null leaves the store's. */
export interface UploadOverrides {
    singleMaxBytes: number | null;
    partBytes: number | null;
}

export function uploadOverrides(env: Env): UploadOverrides {
    return { singleMaxBytes: bytes(env.UPLOAD_SINGLE_MAX_BYTES), partBytes: bytes(env.UPLOAD_PART_BYTES) };
}

const mib = 1024 * 1024;

/** A file up to `singleMaxBytes` goes in one request; a bigger one in parts of `partBytes`, but for the last. A bucket takes up to 5 GiB in one request; the Cloudflare Worker, 100 MB. */
export function uploadSizes(store: FileStore, overrides: UploadOverrides): { singleMaxBytes: number; partBytes: number } {
    const direct = store.links !== null;
    return { singleMaxBytes: overrides.singleMaxBytes ?? (direct ? 5 * 1024 * mib : maxWorkerBodyBytes), partBytes: overrides.partBytes ?? (direct ? 256 * mib : 64 * mib) };
}

export interface FileServices {
    /** The pool's store. Asked for only once the key was authorized or the pool is known to exist: it is the pool's board that says which store it has, and a made-up pool id would open one. */
    store: () => Promise<FileStore>;
    directory: DurableObjectStub<DirectoryObject>;
    pool: DurableObjectStub<PoolObject>;
    overrides: UploadOverrides;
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
async function plan(request: Request, poolId: string, { store: storeOf, directory, pool, overrides }: FileServices): Promise<Response> {
    const authorization = await directory.authorize(bearer(request), poolId);
    if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
    const principal = allow(authorization.principal, "client", "worker", "account", "admin");
    const { sha256, size } = parseUpload(await readJson(request));
    const store = await storeOf();
    // A pool holds the file only while its store has the bytes: after its owner connects another store, it is uploaded again.
    if ((await pool.holdsFile(sha256)) && (await store.head(fileKey(sha256))) !== null) return json({ sha256, exists: true, upload: null } satisfies UploadResponse);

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
    const sizes = uploadSizes(store, overrides);

    if (size <= sizes.singleMaxBytes) {
        const method = store.links === null ? "single" : "presigned";
        const { token, expiresAt } = await pool.createUpload({ accountId: principal.accountId, sha256, size, lifetimeMs, method, objectKey: fileKey(sha256), multipartId: null, partBytes: null });
        let part: UploadPart;
        if (store.links === null) part = { method: "PUT", url: withToken("", token), headers: octets, offset: 0, length: size };
        else {
            const link = await store.links.singlePut(fileKey(sha256), sha256, expiresSeconds);
            part = { method: "PUT", url: link.url, headers: { ...octets, ...link.headers }, offset: 0, length: size };
        }
        const upload: UploadPlan = { parts: [part], complete: method === "single" ? null : { method: "POST", url: withToken("/complete", token), headers: {} }, expiresAt: new Date(expiresAt).toISOString() };
        return json({ sha256, exists: false, upload } satisfies UploadResponse);
    }

    // In parts. Bytes the store already holds for another pool are not overwritten by ones it can't check: these go aside, and are dropped once complete.
    const partBytes = Math.max(store.links === null ? Math.min(sizes.partBytes, maxWorkerBodyBytes) : sizes.partBytes, Math.ceil(size / 10_000));
    const objectKey = (await store.head(fileKey(sha256))) === null ? fileKey(sha256) : `uploads/${crypto.randomUUID()}`;
    const multipartId = await store.createUpload(objectKey);
    const { token, expiresAt } = await pool.createUpload({ accountId: principal.accountId, sha256, size, lifetimeMs, method: "multipart", objectKey, multipartId, partBytes });
    const parts: UploadPart[] = [];
    for (let number = 1, offset = 0; offset < size; number++, offset += partBytes) {
        const length = Math.min(partBytes, size - offset);
        const url = store.links === null ? withToken(`/parts/${number}`, token) : await store.links.partPut(objectKey, multipartId, number, expiresSeconds);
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

/** The one request of a small file's plan, through the Cloudflare Worker. The store checks the bytes' sha256 as it stores them, and the pool holds the file at once. */
async function uploadSingle(request: Request, poolId: string, sha256: Sha256, token: string | null, services: FileServices): Promise<Response> {
    const upload = await allowed(poolId, sha256, token, services);
    if (upload.method !== "single") throw new BoardError("unauthorized", "This upload link is for another kind of upload.");
    contentLength(request, upload.size);
    await (await services.store()).put(fileKey(sha256), request.body, sha256, upload.size);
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
    const length = Math.min(upload.partBytes, upload.size - (number - 1) * upload.partBytes);
    contentLength(request, length);
    const etag = await (await services.store()).uploadPart(upload.objectKey, upload.multipartId, number, request.body!, length);
    return new Response(JSON.stringify({ partNumber: number, etag }), { status: 200, headers: { "Content-Type": "application/json; charset=utf-8", ETag: etag } });
}

/** Ends a plan sent straight to the store or in parts: the object must be in the store, of the size asked for, before the pool holds the file. */
async function complete(request: Request, poolId: string, sha256: Sha256, token: string | null, services: FileServices): Promise<Response> {
    const upload = await allowed(poolId, sha256, token, services);
    const store = await services.store();
    if (upload.method === "presigned") {
        const object = await store.head(upload.objectKey);
        if (object === null) throw new BoardError("missingFiles", "The store has no bytes for the upload yet: send the part first.");
        if (object.size !== upload.size || (object.sha256 !== null && object.sha256 !== sha256)) {
            await store.delete(upload.objectKey);
            throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}, or the size ${upload.size}.`);
        }
    } else if (upload.method === "multipart" && upload.multipartId !== null) {
        const { parts } = parseCompleteUpload(await readJson(request));
        const size = await store.completeUpload(upload.objectKey, upload.multipartId, [...parts].sort((a, b) => a.partNumber - b.partNumber));
        if (size !== upload.size) {
            await store.delete(upload.objectKey);
            throw new BoardError("invalid", `The parts make ${size} bytes, not ${upload.size}.`);
        }
        if (upload.objectKey !== fileKey(sha256)) await store.delete(upload.objectKey);
    } else {
        throw new BoardError("invalid", "This upload ends with its one request: it has nothing to complete.");
    }
    await services.pool.addFile(sha256, upload.size);
    await services.pool.finishUpload(token!);
    return json({ sha256, size: upload.size }, 201);
}

/** HEAD and GET, with a Range to resume a download, or a redirect to a presigned link for one who asks. */
async function read(request: Request, poolId: string, sha256: Sha256, { store: storeOf, directory, pool }: FileServices): Promise<Response> {
    const authorization = await directory.authorize(bearer(request), poolId);
    if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
    const missing = errorResponse("notFound", `The pool holds no file ${sha256}.`);
    if (!(await pool.holdsFile(sha256))) return missing;
    const store = await storeOf();
    const head = await store.head(fileKey(sha256));
    if (head === null) return missing;
    const headers: Record<string, string> = { "Content-Type": "application/octet-stream", ETag: `"${sha256}"`, "Accept-Ranges": "bytes", "Cache-Control": "private, max-age=31536000, immutable" };

    if (request.method === "GET" && store.links !== null && new URL(request.url).searchParams.get("redirect") === "1") {
        const link = await store.links.get(fileKey(sha256), 60 * 60);
        return new Response(null, { status: 302, headers: { Location: link, "Cache-Control": "no-store" } });
    }

    const range = parseRange(request.headers.get("Range"), head.size);
    if (range === "unsatisfiable") return new Response(null, { status: 416, headers: { "Content-Range": `bytes */${head.size}` } });
    if (request.method === "HEAD") return new Response(null, { headers: { ...headers, "Content-Length": String(head.size) } });
    const object = await store.get(fileKey(sha256), range);
    if (object === null) return missing;
    if (range === null) return new Response(object.body, { headers: { ...headers, "Content-Length": String(head.size) } });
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
