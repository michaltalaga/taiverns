import type { DirectoryObject } from "./directory-object";
import type { PoolObject } from "./pool-object";

/** The Cloudflare Worker's bindings, as wrangler.jsonc declares them. */
export interface Env {
    /** Each pool's board, named by the pool's id. */
    POOLS: DurableObjectNamespace<PoolObject>;
    /** The directory: one object, named "directory". */
    DIRECTORY: DurableObjectNamespace<DirectoryObject>;
    FILES: R2Bucket;
    /** The admin key: a Cloudflare Worker secret (`wrangler secret put ADMIN_KEY`), or `.dev.vars` under `wrangler dev`. */
    ADMIN_KEY?: string;
    /** How long a lease lasts without a heartbeat, in seconds. Default 60. */
    LEASE_SECONDS?: string;
}
