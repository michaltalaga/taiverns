// Presigned links to R2, through its S3 API (DESIGN.md, "Files"): a link carries its own signature (AWS Signature
// Version 4, in the query), so that the bytes of a big file go between the client and R2 without passing through the
// Cloudflare Worker. Signing needs an R2 API token's access key, which the Cloudflare Worker has as secrets; without one,
// the server hands out links to itself instead (files.ts).

const encoder = new TextEncoder();

/** An R2 API token's S3 credentials, and the bucket they reach. */
export interface R2Credentials {
    accountId: string;
    accessKeyId: string;
    secretAccessKey: string;
    bucket: string;
}

/** What a presigned link is for. Headers listed here are signed: the request must send them as they are. */
export interface PresignRequest {
    method: "GET" | "PUT" | "HEAD";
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

/** A link to an object of the R2 bucket, signed for one request. */
export function r2Presign(credentials: R2Credentials, method: PresignRequest["method"], key: string, options: { query?: Record<string, string>; headers?: Record<string, string>; expiresSeconds: number; now: Date }): Promise<string> {
    const url = `https://${credentials.accountId}.r2.cloudflarestorage.com/${encodePath(credentials.bucket)}/${encodePath(key)}`;
    return presign({ method, url, region: "auto", service: "s3", accessKeyId: credentials.accessKeyId, secretAccessKey: credentials.secretAccessKey, ...options });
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
