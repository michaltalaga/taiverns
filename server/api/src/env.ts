import type { DirectoryObject } from "./directory-object";
import type { PoolObject } from "./pool-object";

/** The Cloudflare Worker's bindings, as wrangler.jsonc declares them. */
export interface Env {
    /** Each pool's board, named by the pool's id. */
    POOLS: DurableObjectNamespace<PoolObject>;
    /** The directory: one object, named "directory". */
    DIRECTORY: DurableObjectNamespace<DirectoryObject>;

    /** How long a lease lasts without a heartbeat, in seconds. Default 60. */
    LEASE_SECONDS?: string;
    /** A file up to this many bytes is uploaded to a pool's store in one request; a bigger one in parts. Default 5 GiB. */
    UPLOAD_SINGLE_MAX_BYTES?: string;
    /** The size of each part of a bigger file. Default 256 MiB. */
    UPLOAD_PART_BYTES?: string;

    /**
     * The server's app registered with Microsoft, which signs a pool's owner in to OneDrive for the pool's store, as
     * secrets (`wrangler secret put`); without them the server offers no OneDrive store (DESIGN.md, "Running a server").
     */
    ONEDRIVE_CLIENT_ID?: string;
    ONEDRIVE_CLIENT_SECRET?: string;
    /** The server's app registered with Google, for Google Drive, the same way. Both apps also sign users in, with Microsoft and Google (CONTEXT.md, decision 67). */
    GOOGLE_CLIENT_ID?: string;
    GOOGLE_CLIENT_SECRET?: string;
    /** The server's app registered with GitHub, which signs users in with GitHub; without it, nobody signs in there. */
    GITHUB_CLIENT_ID?: string;
    GITHUB_CLIENT_SECRET?: string;
    /** Where the providers are, for tests that stand in for them; each defaults to the provider's own. */
    ONEDRIVE_LOGIN_URL?: string;
    ONEDRIVE_GRAPH_URL?: string;
    GOOGLE_AUTH_URL?: string;
    GOOGLE_TOKEN_URL?: string;
    GOOGLE_API_URL?: string;
    GITHUB_LOGIN_URL?: string;
    GITHUB_API_URL?: string;
}
