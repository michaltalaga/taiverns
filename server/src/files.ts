// Files by sha256, in R2 (DESIGN.md, "Files"; step 1b of the plan). The Cloudflare Worker serves these routes itself.
// The bytes are stored once, under their hash, but each pool holds its own files: whether a pool has a file is answered
// for that pool only, and reading one needs a key of a pool that holds it.
//
//   HEAD /pools/{pool}/files/{sha256}            any key of the pool: 200 with the size, or 404
//   GET  /pools/{pool}/files/{sha256}            any key of the pool: the bytes
//   POST /pools/{pool}/files                     a client or worker key of the pool: { sha256, size } → an upload link, unless the pool holds the file
//   PUT  /pools/{pool}/files/{sha256}?token=…    the upload link: no key, the token is in it
//
// A pool lacking a file gets an upload link even when R2 has the bytes for another pool: the upload proves the caller
// has them. For now the link points at the Cloudflare Worker, which streams the bytes into R2 and has R2 check their
// sha256. Presigned R2 links come in step 2, with the large model files, which all pools share; the client sends
// whatever request the link describes, so it won't change.

import type { Sha256, UploadResponse } from "@taiverns/shared";
import { allow, bearer } from "./auth";
import type { DirectoryObject } from "./directory-object";
import { BoardError, errorResponse, json, refusal } from "./errors";
import type { PoolObject } from "./pool-object";
import { isSha256, parseUpload, readJson } from "./validate";

/** The most a file may weigh to go through the Cloudflare Worker, whose request bodies are limited to 100 MB. */
export const maxUploadBytes = 100 * 1000 * 1000;

export function fileKey(sha256: Sha256): string {
    return `files/${sha256}`;
}

export interface FileServices {
    files: R2Bucket;
    directory: DurableObjectStub<DirectoryObject>;
    pool: DurableObjectStub<PoolObject>;
}

/** Serves `/pools/{pool}/files` and `/pools/{pool}/files/{sha256}`; `sha256` is null for the first. */
export async function handleFiles(request: Request, poolId: string, sha256: string | null, services: FileServices): Promise<Response> {
    try {
        return await route(request, poolId, sha256, services);
    } catch (error) {
        return refusal(error);
    }
}

async function route(request: Request, poolId: string, sha256: string | null, { files, directory, pool }: FileServices): Promise<Response> {
    const url = new URL(request.url);
    const method = request.method;

    if (sha256 === null) {
        if (method !== "POST") return errorResponse("notFound", `There is no ${method} ${url.pathname}.`);
        const authorization = await directory.authorize(bearer(request), poolId);
        if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
        const principal = allow(authorization.principal, "client", "worker", "admin");
        const upload = parseUpload(await readJson(request));
        if (upload.size > maxUploadBytes) throw new BoardError("tooLarge", `A file may weigh at most ${maxUploadBytes} bytes until presigned R2 links come in.`);
        if (await pool.holdsFile(upload.sha256)) return json({ sha256: upload.sha256, exists: true, upload: null } satisfies UploadResponse);
        const { token, expiresAt } = await pool.createUpload(principal.accountId, upload.sha256, upload.size);
        const link = new URL(`/pools/${encodeURIComponent(poolId)}/files/${upload.sha256}`, url);
        link.searchParams.set("token", token);
        return json({ sha256: upload.sha256, exists: false, upload: { method: "PUT", url: link.toString(), headers: { "Content-Type": "application/octet-stream" }, expiresAt: new Date(expiresAt).toISOString() } } satisfies UploadResponse);
    }

    if (!isSha256(sha256)) throw new BoardError("invalid", "A file is named by its sha256: 64 lowercase hex digits.");

    if (method === "PUT") return upload(request, poolId, sha256, url.searchParams.get("token"), { files, directory, pool });

    if (method === "HEAD" || method === "GET") {
        const authorization = await directory.authorize(bearer(request), poolId);
        if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
        const missing = errorResponse("notFound", `The pool holds no file ${sha256}.`);
        if (!(await pool.holdsFile(sha256))) return missing;
        const object = method === "HEAD" ? await files.head(fileKey(sha256)) : await files.get(fileKey(sha256));
        if (object === null) return missing;
        const headers = { "Content-Type": "application/octet-stream", "Content-Length": String(object.size), ETag: `"${sha256}"`, "Cache-Control": "private, max-age=31536000, immutable" };
        return new Response(method === "GET" ? (object as R2ObjectBody).body : null, { headers });
    }

    return errorResponse("notFound", `There is no ${method} ${url.pathname}.`);
}

/** An upload link carries no key, so the pool's existence is checked with the directory before the pool's board is touched: otherwise a made-up pool id would open a board, storage and all. A made-up pool is refused as a made-up token is, so that nobody learns which pools exist. */
async function upload(request: Request, poolId: string, sha256: Sha256, token: string | null, { files, directory, pool }: FileServices): Promise<Response> {
    const allowed = token === null || !(await directory.poolExists(poolId)) ? null : await pool.checkUpload(token, sha256);
    if (allowed === null) return errorResponse("unauthorized", "The upload link is unknown, for another file or pool, or expired: ask for a new one with POST /pools/{pool}/files.");
    const length = request.headers.get("Content-Length");
    if (length === null) throw new BoardError("lengthRequired", "Send the file with a Content-Length.");
    if (Number(length) !== allowed.size) throw new BoardError("invalid", `The link is for ${allowed.size} bytes, not ${length}.`);
    try {
        await files.put(fileKey(sha256), request.body, { sha256 });
    } catch (error) {
        if (error instanceof Error && /sha-?256|checksum|digest/i.test(error.message)) throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}.`);
        throw error;
    }
    await pool.addFile(sha256, allowed.size);
    return json({ sha256, size: allowed.size }, 201);
}
