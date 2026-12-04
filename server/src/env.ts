import type { DirectoryObject } from "./directory-object";
import type { PoolObject } from "./pool-object";

/** The Cloudflare Worker's bindings, as wrangler.jsonc declares them. */
export interface Env {
    /** Each pool's board, named by the pool's id. */
    POOLS: DurableObjectNamespace<PoolObject>;
    /** The directory: one object, named "directory". */
    DIRECTORY: DurableObjectNamespace<DirectoryObject>;
    /** The server's own bucket: the store of a pool whose owner connected none (file-store.ts). */
    FILES: R2Bucket;
    /** The admin key: a Cloudflare Worker secret (`wrangler secret put ADMIN_KEY`), or `.dev.vars` under `wrangler dev`. */
    ADMIN_KEY?: string;
    /** How long a lease lasts without a heartbeat, in seconds. Default 60. */
    LEASE_SECONDS?: string;
    /** A file up to this many bytes is uploaded in one request; a bigger one in parts. Default 5 GiB to a pool's own bucket, 100 MB through the Cloudflare Worker. */
    UPLOAD_SINGLE_MAX_BYTES?: string;
    /** The size of each part of a bigger file. Default 256 MiB to a pool's own bucket, 64 MiB through the Cloudflare Worker. */
    UPLOAD_PART_BYTES?: string;
}
