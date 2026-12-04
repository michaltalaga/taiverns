// tAIverns' server: the Cloudflare Worker named taiverns. A pool's jobs and workers' connections go to the pool's own
// Durable Object, once the directory has authorized the key for the pool; its files are served here, from R2; accounts
// and the managing of pools go to the directory. The dashboard's static files are served ahead of all of it, by
// Cloudflare (wrangler.jsonc, "assets"), from npm/dashboard's build.

import { bearer, principalHeader } from "./auth";
import type { Env } from "./env";
import { errorResponse } from "./errors";
import { fileSettings, handleFiles } from "./files";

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

        if (collection === "files" && rest.length <= 2) return handleFiles(request, poolId, sha256 ?? null, rest, { files: env.FILES, directory, pool, settings: fileSettings(env), now: () => new Date() });

        if (collection === "jobs" || collection === "workers" || collection === "board" || collection === "models") {
            const authorization = await directory.authorize(bearer(request), poolId);
            if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
            const headers = new Headers(request.headers);
            headers.set(principalHeader, JSON.stringify(authorization.principal));
            return pool.fetch(new Request(request, { headers }));
        }

        return directory.fetch(request);
    },
} satisfies ExportedHandler<Env>;

/** The path's segments, decoded; null when one has a malformed %-escape. The Durable Objects decode the same path again, which then can't fail. */
function pathSegments(request: Request): string[] | null {
    try {
        return new URL(request.url).pathname.split("/").filter((segment) => segment !== "").map(decodeURIComponent);
    } catch (error) {
        if (error instanceof URIError) return null;
        throw error;
    }
}
