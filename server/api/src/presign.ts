// Presigned links to an S3-compatible bucket (DESIGN.md, "Files"): a link carries its own signature (AWS Signature
// Version 4, in the query), so that the bytes of a big file go between the client and the bucket without passing through
// the Cloudflare Worker. Signing needs the access key of the bucket a pool's owner connected (s3-store.ts); a pool with
// none holds no files (file-store.ts).

const encoder = new TextEncoder();

/** An S3-compatible bucket and the credentials that sign for it. R2 is one: its endpoint is https://{account id}.r2.cloudflarestorage.com, and its region "auto". */
export interface S3Credentials {
    /** The endpoint's origin, without a path or a trailing slash: https://host[:port]. The bucket is addressed in the path. */
    endpoint: string;
    bucket: string;
    accessKeyId: string;
    secretAccessKey: string;
    region: string;
}

/** What a presigned link is for. Headers listed here are signed: the request must send them as they are. */
export interface PresignRequest {
    method: "GET" | "PUT" | "HEAD" | "POST" | "DELETE";
    /** The object's URL, without a query: https://<host>/<path>. */
    url: string;
    /** Query parameters the request carries besides the signature's, such as an upload's partNumber and uploadId. */
    query?: Record<string, string>;
    headers?: Record<string, string>;
    region: string;
    service: string;
    accessKeyId: string;
    secretAccessKey: string;
    /** How long the link works, in seconds: at most 7 days. */
    expiresSeconds: number;
    now: Date;
}

/** A link to an object of the bucket, signed for one request; to the bucket itself, as for a listing, when `key` is empty. */
export function s3Presign(credentials: S3Credentials, method: PresignRequest["method"], key: string, options: { query?: Record<string, string>; headers?: Record<string, string>; expiresSeconds: number; now: Date }): Promise<string> {
    const bucket = `${credentials.endpoint}/${encodePath(credentials.bucket)}`;
    const url = key === "" ? bucket : `${bucket}/${encodePath(key)}`;
    return presign({ method, url, region: credentials.region, service: "s3", accessKeyId: credentials.accessKeyId, secretAccessKey: credentials.secretAccessKey, ...options });
}

export async function presign(request: PresignRequest): Promise<string> {
    const url = new URL(request.url);
    const stamp = amzDate(request.now);
    const day = stamp.slice(0, 8);
    const scope = `${day}/${request.region}/${request.service}/aws4_request`;
    const headers: Record<string, string> = { host: url.host };
    for (const [name, value] of Object.entries(request.headers ?? {})) headers[name.toLowerCase()] = value.trim();
    const signedHeaders = Object.keys(headers).sort().join(";");
    const query: Record<string, string> = {
        ...request.query,
        "X-Amz-Algorithm": "AWS4-HMAC-SHA256",
        "X-Amz-Credential": `${request.accessKeyId}/${scope}`,
        "X-Amz-Date": stamp,
        "X-Amz-Expires": String(Math.min(Math.max(Math.round(request.expiresSeconds), 1), 7 * 24 * 60 * 60)),
        "X-Amz-SignedHeaders": signedHeaders,
    };
    const canonicalQuery = Object.keys(query).sort().map((name) => `${encode(name)}=${encode(query[name]!)}`).join("&");
    const canonicalHeaders = Object.keys(headers).sort().map((name) => `${name}:${headers[name]}\n`).join("");
    const canonicalRequest = [request.method, url.pathname, canonicalQuery, canonicalHeaders, signedHeaders, "UNSIGNED-PAYLOAD"].join("\n");
    const toSign = ["AWS4-HMAC-SHA256", stamp, scope, hex(await crypto.subtle.digest("SHA-256", encoder.encode(canonicalRequest)))].join("\n");
    let key: ArrayBuffer = encoder.encode(`AWS4${request.secretAccessKey}`).buffer as ArrayBuffer;
    for (const part of [day, request.region, request.service, "aws4_request"]) key = await hmac(key, part);
    const signature = hex(await hmac(key, toSign));
    return `${url.origin}${url.pathname}?${canonicalQuery}&X-Amz-Signature=${signature}`;
}

/** A sha256 in hex, as the base64 that x-amz-checksum-sha256 takes. */
export function base64Sha256(sha256: string): string {
    const bytes = sha256.match(/../g)!.map((pair) => parseInt(pair, 16));
    return btoa(String.fromCharCode(...bytes));
}

/** The base64 that x-amz-checksum-sha256 carries, as a sha256 in hex. */
export function hexSha256(base64: string): string {
    return [...atob(base64)].map((character) => character.charCodeAt(0).toString(16).padStart(2, "0")).join("");
}

async function hmac(key: ArrayBuffer, text: string): Promise<ArrayBuffer> {
    const imported = await crypto.subtle.importKey("raw", key, { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
    return crypto.subtle.sign("HMAC", imported, encoder.encode(text));
}

function hex(buffer: ArrayBuffer): string {
    return [...new Uint8Array(buffer)].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

/** 20130524T000000Z */
function amzDate(date: Date): string {
    return date.toISOString().replace(/[-:]/g, "").replace(/\.\d{3}/, "");
}

/** RFC 3986: everything but unreserved characters is %-escaped. */
function encode(text: string): string {
    return encodeURIComponent(text).replace(/[!'()*]/g, (character) => `%${character.charCodeAt(0).toString(16).toUpperCase()}`);
}

function encodePath(path: string): string {
    return path.split("/").map(encode).join("/");
}
