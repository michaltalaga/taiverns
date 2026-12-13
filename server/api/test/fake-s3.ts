// A bucket in memory that answers the S3 API's calls the way S3Store makes them: objects with their checksums, uploads
// in parts and their abort, Range, and a listing by prefix. It checks which access key signed a request, but not the signature itself, which presign.test.ts
// checks against AWS's own example. Tests hand its fetch to S3Store, or to a pool's Durable Object in place of the network;
// the contract tests reach it over HTTP (fake-s3-server.mjs), so it is TypeScript that Node runs as it is.

import type { FetchLike } from "../src/s3-store";
import type { S3Credentials } from "../src/presign";

interface FakeObject {
    bytes: Uint8Array;
    /** The base64 of its sha256, as x-amz-checksum-sha256; null for one put together from parts. */
    checksum: string | null;
}

export class FakeS3 {
    readonly objects = new Map<string, FakeObject>();
    /** Every request, in order. */
    readonly requests: { method: string; url: URL; headers: Headers }[] = [];
    /** Set, every request is answered with this error, as a bucket that refuses would. */
    refuse: { status: number; code: string; message: string } | null = null;
    /** Set, every request fails before an answer, as one to an endpoint that can't be reached does. */
    unreachable: string | null = null;
    private readonly uploads = new Map<string, { key: string; parts: Map<number, { bytes: Uint8Array; etag: string }> }>();
    private uploadCount = 0;
    readonly credentials: S3Credentials;

    constructor(credentials: S3Credentials = { endpoint: "https://my-store.test", bucket: "my-bucket", accessKeyId: "my-access-key-id", secretAccessKey: "my-secret-access-key", region: "auto" }) {
        this.credentials = credentials;
    }

    readonly fetch: FetchLike = async (request) => {
        const url = new URL(request.url);
        this.requests.push({ method: request.method, url, headers: request.headers });
        if (this.unreachable !== null) throw new TypeError(this.unreachable);
        if (url.origin !== this.credentials.endpoint) throw new TypeError(`No store at ${url.origin}.`);
        if (this.refuse !== null) return error(this.refuse.status, this.refuse.code, this.refuse.message);
        if (!url.searchParams.get("X-Amz-Credential")?.startsWith(`${this.credentials.accessKeyId}/`)) return error(403, "InvalidAccessKeyId", "The access key doesn't exist.");
        const [, bucket, ...path] = url.pathname.split("/");
        if (bucket !== this.credentials.bucket) return error(404, "NoSuchBucket", "The bucket doesn't exist.");
        const key = path.map(decodeURIComponent).join("/");
        const uploadId = url.searchParams.get("uploadId");

        if (request.method === "POST" && url.searchParams.has("uploads")) {
            const id = `upload ${++this.uploadCount} & more`;
            this.uploads.set(id, { key, parts: new Map() });
            return xml(`<InitiateMultipartUploadResult><Bucket>${bucket}</Bucket><Key>${key}</Key><UploadId>${escape(id)}</UploadId></InitiateMultipartUploadResult>`);
        }
        if (request.method === "GET" && key === "" && url.searchParams.get("list-type") === "2") {
            const prefix = url.searchParams.get("prefix") ?? "";
            const keys = [...this.objects.keys()].filter((name) => name.startsWith(prefix)).sort();
            return xml(`<ListBucketResult><Name>${bucket}</Name><Prefix>${escape(prefix)}</Prefix><KeyCount>${keys.length}</KeyCount><IsTruncated>false</IsTruncated>${keys.map((name) => `<Contents><Key>${escape(name)}</Key><Size>${this.objects.get(name)!.bytes.length}</Size></Contents>`).join("")}</ListBucketResult>`);
        }
        if (uploadId !== null) {
            const upload = this.uploads.get(uploadId);
            if (upload === undefined || upload.key !== key) return error(404, "NoSuchUpload", "The upload doesn't exist.");
            if (request.method === "DELETE") {
                this.uploads.delete(uploadId);
                return new Response(null, { status: 204 });
            }
            if (request.method === "PUT") {
                const number = Number(url.searchParams.get("partNumber"));
                const bytes = new Uint8Array(await request.arrayBuffer());
                const etag = `"part ${number}, ${(await checksum(bytes)).slice(0, 8)}"`;
                upload.parts.set(number, { bytes, etag });
                return new Response(null, { headers: { ETag: etag } });
            }
            if (request.method === "POST") {
                const body = await request.text();
                const named = [...body.matchAll(/<Part><PartNumber>(\d+)<\/PartNumber><ETag>([^<]*)<\/ETag><\/Part>/g)].map((match) => ({ number: Number(match[1]), etag: match[2]!.replace(/&quot;/g, '"') }));
                const parts = named.map((part) => upload.parts.get(part.number));
                if (named.length === 0 || named.some((part, index) => parts[index]?.etag.replace(/"/g, "") !== part.etag.replace(/"/g, ""))) return error(400, "InvalidPart", "A part named isn't one uploaded.");
                this.objects.set(key, { bytes: concat(parts.map((part) => part!.bytes)), checksum: null });
                this.uploads.delete(uploadId);
                return xml(`<CompleteMultipartUploadResult><Key>${key}</Key></CompleteMultipartUploadResult>`);
            }
        }
        if (request.method === "PUT") {
            const bytes = new Uint8Array(await request.arrayBuffer());
            const sent = request.headers.get("x-amz-checksum-sha256");
            if (sent !== null && sent !== (await checksum(bytes))) return error(400, "BadDigest", "The checksum doesn't match the bytes.");
            this.objects.set(key, { bytes, checksum: await checksum(bytes) });
            return new Response(null, { headers: { ETag: `"${(await checksum(bytes)).slice(0, 8)}"` } });
        }
        const object = this.objects.get(key);
        if (request.method === "DELETE") {
            this.objects.delete(key);
            return new Response(null, { status: 204 });
        }
        if (object === undefined) return request.method === "HEAD" ? new Response(null, { status: 404 }) : error(404, "NoSuchKey", "The object doesn't exist.");
        if (request.method === "HEAD") {
            const headers: Record<string, string> = { "Content-Length": String(object.bytes.length) };
            if (request.headers.get("x-amz-checksum-mode") === "ENABLED" && object.checksum !== null) headers["x-amz-checksum-sha256"] = object.checksum;
            return new Response(null, { headers });
        }
        if (request.method === "GET") {
            const range = /^bytes=(\d+)-(\d+)$/.exec(request.headers.get("Range") ?? "");
            if (range === null) return new Response(object.bytes);
            return new Response(object.bytes.slice(Number(range[1]), Number(range[2]) + 1), { status: 206 });
        }
        return error(405, "MethodNotAllowed", "The method isn't allowed.");
    };

    /** The ids of the uploads in parts begun and neither completed nor aborted. */
    uploadIds(): string[] {
        return [...this.uploads.keys()];
    }

    /** The requests that reached a key, as method and key. */
    calls(): [string, string][] {
        return this.requests.map((request) => [request.method, request.url.pathname.split("/").slice(2).map(decodeURIComponent).join("/")]);
    }
}

function error(status: number, code: string, message: string): Response {
    return new Response(`<?xml version="1.0" encoding="UTF-8"?><Error><Code>${code}</Code><Message>${escape(message)}</Message></Error>`, { status, headers: { "Content-Type": "application/xml" } });
}

function xml(body: string): Response {
    return new Response(`<?xml version="1.0" encoding="UTF-8"?>${body}`, { headers: { "Content-Type": "application/xml" } });
}

function escape(text: string): string {
    return text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}

async function checksum(bytes: Uint8Array): Promise<string> {
    return btoa(String.fromCharCode(...new Uint8Array(await crypto.subtle.digest("SHA-256", bytes))));
}

function concat(chunks: Uint8Array[]): Uint8Array {
    const all = new Uint8Array(chunks.reduce((total, chunk) => total + chunk.length, 0));
    let offset = 0;
    for (const chunk of chunks) {
        all.set(chunk, offset);
        offset += chunk.length;
    }
    return all;
}
