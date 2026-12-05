// Where a pool's file bytes live (DESIGN.md, "Files"): the S3-compatible bucket its owner connected (s3-store.ts), or,
// while it has none, the server's own bound bucket (BindingStore, below). files.ts serves the file routes over either,
// and clients and workers can't tell which: they follow the links the server hands out. A store with links signs them
// for the bucket itself, so the bytes don't pass through the Cloudflare Worker; one without has them streamed through it.
// Keys are the files' own ("files/{sha256}"), or an upload's aside, so a store may hold anything a pool uploads.

import type { Sha256 } from "@taiverns/shared";
import { BoardError } from "./errors";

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
    /** Null: the store signs no links, and every byte goes through the Cloudflare Worker. */
    readonly links: FileLinks | null;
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
}

/** The server's own bucket, bound to the Cloudflare Worker (wrangler.jsonc, FILES), for pools whose owner connected none. It signs no links. */
export class BindingStore implements FileStore {
    readonly links = null;

    constructor(private readonly bucket: R2Bucket) {}

    async head(key: string): Promise<StoredObject | null> {
        const object = await this.bucket.head(key);
        if (object === null) return null;
        const checksum = object.checksums.sha256;
        return { size: object.size, sha256: checksum === undefined ? null : [...new Uint8Array(checksum)].map((byte) => byte.toString(16).padStart(2, "0")).join("") };
    }

    async put(key: string, body: ReadableStream | null, sha256: Sha256): Promise<void> {
        try {
            await this.bucket.put(key, body, { sha256 });
        } catch (error) {
            if (error instanceof Error && /sha-?256|checksum|digest/i.test(error.message)) throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}.`);
            throw error;
        }
    }

    async get(key: string, range: { offset: number; length: number } | null): Promise<{ body: ReadableStream } | null> {
        const object = range === null ? await this.bucket.get(key) : await this.bucket.get(key, { range });
        return object === null ? null : { body: object.body };
    }

    async delete(key: string): Promise<void> {
        await this.bucket.delete(key);
    }

    async createUpload(key: string): Promise<string> {
        return (await this.bucket.createMultipartUpload(key)).uploadId;
    }

    async uploadPart(key: string, uploadId: string, partNumber: number, body: ReadableStream): Promise<string> {
        return (await this.bucket.resumeMultipartUpload(key, uploadId).uploadPart(partNumber, body)).etag;
    }

    async completeUpload(key: string, uploadId: string, parts: { partNumber: number; etag: string }[]): Promise<number> {
        try {
            return (await this.bucket.resumeMultipartUpload(key, uploadId).complete(parts)).size;
        } catch (error) {
            throw new BoardError("invalid", `The store couldn't put the parts together: ${error instanceof Error ? error.message : String(error)}`);
        }
    }
}
