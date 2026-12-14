// Where a pool's file bytes live (DESIGN.md, "Files"): the store its owner connected, opened by its provider
// (store-providers.ts): an S3-compatible bucket (s3-store.ts), or a folder in OneDrive (onedrive-store.ts) or Google
// Drive (google-drive-store.ts). A pool with none holds no files. files.ts serves the file routes over it, and clients
// and workers follow the links it makes for the store itself, so the bytes don't pass through the Cloudflare Worker.
// Keys are the files' own ("files/{sha256}"), or an upload's aside, so a store may hold anything a pool uploads.

import type { Sha256 } from "@taiverns/shared";

/** What a store holds under a key. `sha256` is in hex; null when the store recorded none, as for an object uploaded in parts. */
export interface StoredObject {
    size: number;
    sha256: Sha256 | null;
}

/** One request that sends bytes to the store, as a client sends it: with these headers, and no key of the server's. */
export interface UploadLink {
    url: string;
    headers: Record<string, string>;
}

/** Links to the store itself, each good for one request, so that the bytes go between it and the client. */
export interface FileLinks {
    /**
     * A PUT of a whole object of `size` bytes, with the headers it must send. A store that checks the bytes against the
     * sha256 as it stores them is told it here. Null when the store took the bytes already, as it may an empty file.
     */
    singlePut(key: string, sha256: Sha256, size: number, expiresSeconds: number): Promise<UploadLink | null>;
    /** A PUT of one part of an upload in parts of a file of `size` bytes: the bytes from `offset`, `length` of them. */
    partPut(key: string, uploadId: string, part: { number: number; offset: number; length: number }, size: number, expiresSeconds: number): Promise<UploadLink>;
    /** A GET of the object, which takes a Range. */
    get(key: string, expiresSeconds: number): Promise<string>;
}

/** Sizes from the Cloudflare Worker's variables, UPLOAD_SINGLE_MAX_BYTES and UPLOAD_PART_BYTES, over a store's own; null leaves the store's. */
export interface UploadOverrides {
    singleMaxBytes: number | null;
    partBytes: number | null;
}

/** How a store takes a file: up to `singleMaxBytes` in one request, and a bigger one in parts of `partBytes`, but for the last. */
export interface UploadSizes {
    singleMaxBytes: number;
    partBytes: number;
}

export interface FileStore {
    readonly links: FileLinks;
    /** How this store takes a file of `size` bytes, with the server's overrides. */
    uploadSizes(size: number, overrides: UploadOverrides): UploadSizes;
    /** Whether an upload in parts is completed by naming each part by the ETag its response carried. */
    readonly partETags: boolean;
    /** How many requests deleting one file takes, which bounds how many the board deletes in one wake. */
    readonly requestsPerDelete: number;
    head(key: string): Promise<StoredObject | null>;
    /** Stores the bytes under `key`, checking them against `sha256`; a mismatch is a BoardError "hashMismatch", and stores nothing. */
    put(key: string, body: ReadableStream | null, sha256: Sha256, size: number): Promise<void>;
    get(key: string, range: { offset: number; length: number } | null): Promise<{ body: ReadableStream } | null>;
    /** Deletes the object, if there is one. */
    delete(key: string): Promise<void>;
    /** Starts an upload in parts to `key`, of a file of `size` bytes, and returns its id. */
    createUpload(key: string, size: number): Promise<string>;
    /** Ends an upload in parts once every part was sent, and returns the object's size. A store that refuses the parts is a BoardError "invalid". */
    completeUpload(key: string, uploadId: string, parts: { partNumber: number; etag: string }[]): Promise<number>;
    /** Abandons an upload in parts, and the parts it stored; one the store no longer has is done already. */
    abortUpload(key: string, uploadId: string): Promise<void>;
    /** The keys of the objects under `prefix`, which ends with "/", at most the first thousand. */
    list(prefix: string): Promise<string[]>;
}

/** The sha256 of the bytes, in hex. */
export async function sha256OfBytes(bytes: Uint8Array): Promise<Sha256> {
    return [...new Uint8Array(await crypto.subtle.digest("SHA-256", bytes))].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

/** All of a body's bytes: for the small objects the server stores itself, a probe or a pool's mark. */
export async function bytesOf(body: ReadableStream | null): Promise<Uint8Array> {
    return body === null ? new Uint8Array(0) : new Uint8Array(await new Response(body).arrayBuffer());
}
