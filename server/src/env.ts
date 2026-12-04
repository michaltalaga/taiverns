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
    /**
     * An R2 API token's S3 credentials (secrets) and the account the bucket is in, for presigned links: big files then go
     * between clients and R2 without passing through the Cloudflare Worker. Without them, links point at the Cloudflare Worker.
     */
    R2_ACCOUNT_ID?: string;
    R2_ACCESS_KEY_ID?: string;
    R2_SECRET_ACCESS_KEY?: string;
    /** The bucket's name, for presigned links. Default "taiverns-files", as in wrangler.jsonc. */
    R2_BUCKET?: string;
    /** A file up to this many bytes is uploaded in one request; a bigger one in parts. Default 5 GiB to R2, 100 MB through the Cloudflare Worker. */
    UPLOAD_SINGLE_MAX_BYTES?: string;
    /** The size of each part of a bigger file. Default 256 MiB to R2, 64 MiB through the Cloudflare Worker. */
    UPLOAD_PART_BYTES?: string;
}
