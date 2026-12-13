// tAIverns' server: the Cloudflare Worker named taiverns. A pool's jobs, workers' connections, models and store go to
// the pool's own Durable Object, once the directory has authorized the key for the pool; its files are served here, from
// the bucket its owner connected as its store; accounts and the managing of pools go to the directory. The dashboard's
// static files are served ahead of all of it, by Cloudflare (wrangler.jsonc, "assets"), from server/dashboard's build.

import { bearer, principalHeader } from "./auth";
import type { Env } from "./env";
import { errorResponse } from "./errors";
import type { FileStore } from "./file-store";
import { handleFiles, uploadOverrides } from "./files";
import type { PoolObject } from "./pool-object";
import { S3Store } from "./s3-store";

export { DirectoryObject } from "./directory-object";
export { PoolObject } from "./pool-object";

export default {
    async fetch(request, env): Promise<Response> {
        const directory = env.DIRECTORY.get(env.DIRECTORY.idFromName("directory"));
        const segments = pathSegments(request);
        if (segments === null) return errorResponse("invalid", "The path has a malformed %-escape.");
        const [pools, poolId, collection, sha256, ...rest] = segments;
        if (pools !== "pools" || poolId === undefined) return directory.fetch(request);
        const pool = env.POOLS.get(env.POOLS.idFromName(poolId));

        if (collection === "files" && rest.length <= 1) return handleFiles(request, poolId, sha256 ?? null, rest, { store: storeOf(pool), directory, pool, overrides: uploadOverrides(env), now: () => new Date() });

        if (collection === "jobs" || collection === "events" || collection === "workers" || collection === "board" || collection === "queue" || collection === "models" || collection === "store" || collection === "settings" || collection === "storage") {
            const authorization = await directory.authorize(bearer(request), poolId);
            if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
            const headers = new Headers(request.headers);
            headers.set(principalHeader, JSON.stringify(authorization.principal));
            return pool.fetch(new Request(request, { headers }));
        }

        return directory.fetch(request);
    },
} satisfies ExportedHandler<Env>;

/** The pool's store, asked of its board once, when first needed: the bucket its owner connected; null when it has none. */
function storeOf(pool: DurableObjectStub<PoolObject>): () => Promise<FileStore | null> {
    let store: Promise<FileStore | null> | null = null;
    return () => (store ??= pool.storeConfig().then((config) => (config === null ? null : new S3Store(config, (request) => fetch(request), () => new Date()))));
}

/** The path's segments, decoded; null when one has a malformed %-escape. The Durable Objects decode the same path again, which then can't fail. */
function pathSegments(request: Request): string[] | null {
    try {
        return new URL(request.url).pathname.split("/").filter((segment) => segment !== "").map(decodeURIComponent);
    } catch (error) {
        if (error instanceof URIError) return null;
        throw error;
    }
}
