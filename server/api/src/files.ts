// Files by sha256, in the pool's store (DESIGN.md, "Files"). The Cloudflare Worker serves these routes itself. Each pool
// holds its own files: whether a pool has a file is answered for that pool only, and reading one needs a key of a pool
// that holds it.
//
//   HEAD /pools/{pool}/files/{sha256}                       any key of the pool: 200 with the size, or 404; 410 for a file the pool deleted
//   GET  /pools/{pool}/files/{sha256}                       any key of the pool: the bytes, or a Range of them; with ?redirect=1, a redirect to a presigned link
//   POST /pools/{pool}/files                                any key of the pool: { sha256, size } → an upload plan, unless the pool holds the file
//   POST /pools/{pool}/files/{sha256}/complete?token=…      the end of a plan: the store has the bytes, and the pool holds the file
//
// The store is the bucket the pool's owner connected (s3-store.ts), whose links are presigned, so the bytes don't pass
// through the Cloudflare Worker. A pool with none holds no files: its files go directly between client and worker, and
// asking to upload one is refused with noStore. A file up to a size goes in one request, and the store checks its
// sha256; a bigger one goes in parts, whose whole sha256 no store can check: a worker checks every file it downloads.
// A pool lacking a file gets an upload plan even when the store has the bytes for another pool: the upload proves the
// caller has them.

import type { Sha256, UploadPart, UploadPlan, UploadResponse } from "@taiverns/shared";
import { allow, bearer } from "./auth";
import type { DirectoryObject } from "./directory-object";
import type { Env } from "./env";
import { BoardError, errorResponse, json, refusal } from "./errors";
import type { FileStore } from "./file-store";
import type { PoolObject } from "./pool-object";
import { fileKey, goneMessage } from "./storage";
import { isSha256, parseCompleteUpload, parseUpload, readJson } from "./validate";

export { fileKey };

/** Sizes from the Cloudflare Worker's variables, UPLOAD_SINGLE_MAX_BYTES and UPLOAD_PART_BYTES, over the defaults; null leaves the default. */
export interface UploadOverrides {
    singleMaxBytes: number | null;
    partBytes: number | null;
}

export function uploadOverrides(env: Env): UploadOverrides {
    return { singleMaxBytes: bytes(env.UPLOAD_SINGLE_MAX_BYTES), partBytes: bytes(env.UPLOAD_PART_BYTES) };
}

const mib = 1024 * 1024;

/** A file up to `singleMaxBytes` goes in one request, which a bucket takes up to 5 GiB; a bigger one in parts of `partBytes`, but for the last. */
export function uploadSizes(overrides: UploadOverrides): { singleMaxBytes: number; partBytes: number } {
    return { singleMaxBytes: overrides.singleMaxBytes ?? 5 * 1024 * mib, partBytes: overrides.partBytes ?? 256 * mib };
}

export interface FileServices {
    /** The pool's store; null when its owner connected none. Asked for only once the key was authorized or the pool is known to exist: it is the pool's board that says which store it has, and a made-up pool id would open one. */
    store: () => Promise<FileStore | null>;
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
    if (rest.length === 1 && rest[0] === "complete" && method === "POST") return complete(request, poolId, sha256, url.searchParams.get("token"), services);
    if (rest.length === 0 && (method === "HEAD" || method === "GET")) return read(request, poolId, sha256, services);
    return notFound();
}

/** The pool's store, for a call that needs one. */
async function connectedStore(services: FileServices): Promise<FileStore> {
    const store = await services.store();
    if (store === null) throw new BoardError("noStore", "The pool has no store connected, so it holds no files: they go directly between client and worker. Its owner connects one with PUT /pools/{pool}/store.");
    return store;
}

/** Answers a request to upload with a plan: one request, or parts. */
async function plan(request: Request, poolId: string, services: FileServices): Promise<Response> {
    const { directory, pool, overrides } = services;
    const authorization = await directory.authorize(bearer(request), poolId);
    if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
    const principal = allow(authorization.principal, "client", "worker", "account");
    const { sha256, size } = parseUpload(await readJson(request));
    const store = await connectedStore(services);
    // A pool holds the file only while its store has the bytes: after its owner connects another store, it is uploaded again.
    if ((await pool.holdsFile(sha256)) && (await store.head(fileKey(sha256))) !== null) return json({ sha256, exists: true, upload: null } satisfies UploadResponse);

    // A link lasts an hour, or as long as the bytes take at 1 MB/s, up to the week a presigned link may last.
    const lifetimeMs = Math.min(Math.max(60 * 60 * 1000, size / 1000), 7 * 24 * 60 * 60 * 1000);
    const expiresSeconds = lifetimeMs / 1000;
    const complete = (token: string, headers: Record<string, string>) => {
        const link = new URL(`/pools/${encodeURIComponent(poolId)}/files/${sha256}/complete`, request.url);
        link.searchParams.set("token", token);
        return { method: "POST" as const, url: link.toString(), headers };
    };
    const octets = { "Content-Type": "application/octet-stream" };
    const sizes = uploadSizes(overrides);

    if (size <= sizes.singleMaxBytes) {
        const { token, expiresAt } = await pool.createUpload({ accountId: principal.accountId, sha256, size, lifetimeMs, method: "presigned", objectKey: fileKey(sha256), multipartId: null, partBytes: null });
        const link = await store.links.singlePut(fileKey(sha256), sha256, expiresSeconds);
        const part: UploadPart = { method: "PUT", url: link.url, headers: { ...octets, ...link.headers }, offset: 0, length: size };
        const upload: UploadPlan = { parts: [part], complete: complete(token, {}), expiresAt: new Date(expiresAt).toISOString() };
        return json({ sha256, exists: false, upload } satisfies UploadResponse);
    }

    // In parts. Bytes the store already holds for another pool are not overwritten by ones it can't check: these go aside, and are dropped once complete.
    const partBytes = Math.max(sizes.partBytes, Math.ceil(size / 10_000));
    const objectKey = (await store.head(fileKey(sha256))) === null ? fileKey(sha256) : `uploads/${crypto.randomUUID()}`;
    const multipartId = await store.createUpload(objectKey);
    const { token, expiresAt } = await pool.createUpload({ accountId: principal.accountId, sha256, size, lifetimeMs, method: "multipart", objectKey, multipartId, partBytes });
    const parts: UploadPart[] = [];
    for (let number = 1, offset = 0; offset < size; number++, offset += partBytes) {
        const length = Math.min(partBytes, size - offset);
        parts.push({ method: "PUT", url: await store.links.partPut(objectKey, multipartId, number, expiresSeconds), headers: octets, offset, length });
    }
    const upload: UploadPlan = { parts, complete: complete(token, { "Content-Type": "application/json" }), expiresAt: new Date(expiresAt).toISOString() };
    return json({ sha256, exists: false, upload } satisfies UploadResponse);
}

/** A plan's link carries no key, so the pool's existence is checked with the directory before the pool's board is touched: otherwise a made-up pool id would open a board, storage and all. A made-up pool is refused as a made-up token is, so that nobody learns which pools exist. */
async function allowed(poolId: string, sha256: Sha256, token: string | null, { directory, pool }: FileServices) {
    const upload = token === null || !(await directory.poolExists(poolId)) ? null : await pool.checkUpload(token, sha256);
    if (upload === null) throw new BoardError("unauthorized", "The upload link is unknown, for another file or pool, or expired: ask for a new one with POST /pools/{pool}/files.");
    return upload;
}

/** Ends a plan: the object must be in the store, of the size asked for, before the pool holds the file. */
async function complete(request: Request, poolId: string, sha256: Sha256, token: string | null, services: FileServices): Promise<Response> {
    const upload = await allowed(poolId, sha256, token, services);
    const store = await connectedStore(services);
    if (upload.method === "presigned") {
        const object = await store.head(upload.objectKey);
        if (object === null) throw new BoardError("missingFiles", "The store has no bytes for the upload yet: send the part first.");
        if (object.size !== upload.size || (object.sha256 !== null && object.sha256 !== sha256)) {
            await store.delete(upload.objectKey);
            throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}, or the size ${upload.size}.`);
        }
    } else if (upload.multipartId !== null) {
        const { parts } = parseCompleteUpload(await readJson(request));
        const size = await store.completeUpload(upload.objectKey, upload.multipartId, [...parts].sort((a, b) => a.partNumber - b.partNumber));
        if (size !== upload.size) {
            await store.delete(upload.objectKey);
            throw new BoardError("invalid", `The parts make ${size} bytes, not ${upload.size}.`);
        }
        if (upload.objectKey !== fileKey(sha256)) await store.delete(upload.objectKey);
    }
    await services.pool.addFile(sha256, upload.size);
    await services.pool.finishUpload(token!);
    return json({ sha256, size: upload.size }, 201);
}

/** HEAD and GET, with a Range to resume a download, or a redirect to a presigned link for one who asks. */
async function read(request: Request, poolId: string, sha256: Sha256, services: FileServices): Promise<Response> {
    const authorization = await services.directory.authorize(bearer(request), poolId);
    if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
    const missing = errorResponse("notFound", `The pool holds no file ${sha256}.`);
    if (!(await services.pool.holdsFile(sha256))) {
        const deleted = await services.pool.deletedFile(sha256);
        return deleted === null ? missing : errorResponse("gone", goneMessage(deleted));
    }
    const store = await services.store();
    if (store === null) return missing;
    const head = await store.head(fileKey(sha256));
    if (head === null) return missing;
    const headers: Record<string, string> = { "Content-Type": "application/octet-stream", ETag: `"${sha256}"`, "Accept-Ranges": "bytes", "Cache-Control": "private, max-age=31536000, immutable" };

    if (request.method === "GET" && new URL(request.url).searchParams.get("redirect") === "1") {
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
