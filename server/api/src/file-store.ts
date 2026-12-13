// Where a pool's file bytes live (DESIGN.md, "Files"): the S3-compatible bucket its owner connected (s3-store.ts). A pool
// with none holds no files. files.ts serves the file routes over it, and clients and workers follow the links it signs
// for the bucket itself, so the bytes don't pass through the Cloudflare Worker. Keys are the files' own
// ("files/{sha256}"), or an upload's aside, so a store may hold anything a pool uploads.

import type { Sha256 } from "@taiverns/shared";

/** What a store holds under a key. `sha256` is in hex; null when the store recorded none, as for an object uploaded in parts. */
export interface StoredObject {
    size: number;
    sha256: Sha256 | null;
}

/** Links signed for the bucket itself, each good for one request, so that the bytes go between it and the client. */
export interface FileLinks {
    /** A PUT of a whole object, with the headers it must send: the bucket checks the bytes against the sha256 as it stores them. */
    singlePut(key: string, sha256: Sha256, expiresSeconds: number): Promise<{ url: string; headers: Record<string, string> }>;
    /** A PUT of one part of a multipart upload. */
    partPut(key: string, uploadId: string, partNumber: number, expiresSeconds: number): Promise<string>;
    get(key: string, expiresSeconds: number): Promise<string>;
}

export interface FileStore {
    readonly links: FileLinks;
    head(key: string): Promise<StoredObject | null>;
    /** Stores the bytes under `key`, checking them against `sha256`; a mismatch is a BoardError "hashMismatch", and stores nothing. */
    put(key: string, body: ReadableStream | null, sha256: Sha256, size: number): Promise<void>;
    get(key: string, range: { offset: number; length: number } | null): Promise<{ body: ReadableStream } | null>;
    /** Deletes the object, if there is one. */
    delete(key: string): Promise<void>;
    /** Starts a multipart upload to `key`, and returns its id. */
    createUpload(key: string): Promise<string>;
    /** Stores one part, of `size` bytes, and returns its ETag, which the complete names it by. */
    uploadPart(key: string, uploadId: string, partNumber: number, body: ReadableStream, size: number): Promise<string>;
    /** Puts the parts together, in ascending order of their numbers, and returns the object's size. A store that refuses them is a BoardError "invalid". */
    completeUpload(key: string, uploadId: string, parts: { partNumber: number; etag: string }[]): Promise<number>;
    /** Abandons a multipart upload, and the parts it stored; one the store no longer has is done already. */
    abortUpload(key: string, uploadId: string): Promise<void>;
    /** The keys of the objects under `prefix`, at most the first thousand. */
    list(prefix: string): Promise<string[]>;
}
