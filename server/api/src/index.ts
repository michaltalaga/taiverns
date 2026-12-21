// tAIverns' server: the Cloudflare Worker named taiverns. A pool's jobs, workers' connections, models and store go to
// the pool's own Durable Object, once the directory has authorized the key for the pool; its files are served here, from
// the store its owner connected; accounts and the managing of pools go to the directory. The dashboard's static files
// are served ahead of all of it, by Cloudflare (wrangler.jsonc, "assets"), from server/dashboard's build.
//
//   GET /oauth/{kind}?code=…&state=…        no key: where OneDrive or Google Drive sends the owner's browser back once
//                                           they signed in for a pool's store (CONTEXT.md, decision 62); goes on to the
//                                           pool's Storage tab, with ?store=connected or ?storeError=…
//   GET /sign-in/{provider}?code=…&state=…  no key: where Google, Microsoft or GitHub sends a user's browser back once
//                                           they signed in there (decision 67); goes on to the dashboard, with
//                                           ?signIn={provider} or ?signInError=…

import type { AccountStoreKind, SignInProvider } from "@taiverns/shared";
import { signInProviders } from "@taiverns/shared";
import { bearer, principalHeader } from "./auth";
import type { DirectoryObject } from "./directory-object";
import type { Env } from "./env";
import { BoardError, errorResponse } from "./errors";
import type { FileStore } from "./file-store";
import { handleFiles, uploadOverrides } from "./files";
import type { PoolObject } from "./pool-object";
import { StoreProviders } from "./store-providers";
import { realWait, retryTransient } from "./transient-retry";

export { DirectoryObject } from "./directory-object";
export { PoolObject } from "./pool-object";

const accountStoreKinds: readonly string[] = ["onedrive", "googleDrive"] satisfies AccountStoreKind[];

/** What of a pool its board answers, once the directory has authorized the key for the pool. */
const boardCollections: ReadonlySet<string> = new Set(["jobs", "events", "workers", "board", "job-filters", "stats", "queue", "models", "store", "settings", "storage"]);

export default {
    async fetch(request, env): Promise<Response> {
        const directory = env.DIRECTORY.get(env.DIRECTORY.idFromName("directory"));
        const segments = pathSegments(request);
        if (segments === null) return errorResponse("invalid", "The path has a malformed %-escape.");
        const [pools, poolId, collection, sha256, ...rest] = segments;
        if (pools === "oauth" && poolId !== undefined && accountStoreKinds.includes(poolId) && collection === undefined && request.method === "GET") return signedIn(request, env, poolId as AccountStoreKind, directory);
        if (pools === "sign-in" && poolId !== undefined && (signInProviders as readonly string[]).includes(poolId) && collection === undefined && request.method === "GET") {
            const outcome = await directory.signInBack(poolId as SignInProvider, request.url);
            return Response.redirect(`${new URL(request.url).origin}/?${new URLSearchParams(outcome)}#/`, 303);
        }
        if (pools !== "pools" || poolId === undefined) return directory.fetch(request);
        const pool = env.POOLS.get(env.POOLS.idFromName(poolId));

        if (collection === "files" && rest.length <= 1) {
            const stores = new StoreProviders(env, retryTransient((outgoing) => fetch(outgoing), realWait), () => Date.now(), new URL(request.url).origin);
            return handleFiles(request, poolId, sha256 ?? null, rest, { store: storeOf(pool, stores), directory, pool, overrides: uploadOverrides(env), now: () => new Date() });
        }

        if (collection !== undefined && boardCollections.has(collection)) {
            const authorization = await directory.authorize(bearer(request), poolId);
            if (authorization.principal === null) return errorResponse(authorization.refusal.code, authorization.refusal.message);
            const headers = new Headers(request.headers);
            headers.set(principalHeader, JSON.stringify(authorization.principal));
            return pool.fetch(new Request(request, { headers }));
        }

        return directory.fetch(request);
    },
} satisfies ExportedHandler<Env>;

/** The pool's store, asked of its board once, when first needed, and opened by its provider; null when it has none. */
function storeOf(pool: DurableObjectStub<PoolObject>, stores: StoreProviders): () => Promise<FileStore | null> {
    let store: Promise<FileStore | null> | null = null;
    return () => (store ??= pool.storeConfig().then((answer) => {
        if ("refusal" in answer) throw new BoardError(answer.refusal.code, answer.refusal.message);
        return answer.config === null ? null : stores.open(answer.config);
    }));
}

/**
 * The provider sent the owner's browser back: the pool's board redeems the code and connects the store, and the browser
 * goes on to the pool's Storage tab, which says how it went. The state names the pool; a made-up one opens no board.
 */
async function signedIn(request: Request, env: Env, kind: AccountStoreKind, directory: DurableObjectStub<DirectoryObject>): Promise<Response> {
    const url = new URL(request.url);
    const state = url.searchParams.get("state") ?? "";
    const poolId = state.includes(".") ? state.slice(0, state.indexOf(".")) : "";
    const known = poolId !== "" && (await directory.poolExists(poolId));
    const back = (outcome: Record<string, string>) => Response.redirect(`${url.origin}/?${new URLSearchParams(outcome)}#/${known ? `pools/${encodeURIComponent(poolId)}/storage` : ""}`, 303);
    if (!known) return back({ storeError: "The sign-in is unknown: start it again from the tAIvern's Storage tab." });
    const code = url.searchParams.get("code");
    const error = url.searchParams.get("error_description") ?? url.searchParams.get("error");
    const answer = code !== null && error === null ? { code } : { error: error ?? "it sent no code back." };
    const signIn = await env.POOLS.get(env.POOLS.idFromName(poolId)).finishStoreSignIn(poolId, kind, state, answer);
    return back(signIn.connected ? { store: "connected" } : { storeError: signIn.message });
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
