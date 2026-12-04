// Connecting a bucket as a tAIvern's store (CONTEXT.md, decision 36): what the owner types, turned into the request the
// server checks. Cloudflare R2 is one S3-compatible store among others; for it, the owner gives the account's id, and
// the endpoint follows from it.

import type { ConnectStoreRequest } from "@taiverns/shared";

export type BucketKind = "r2" | "s3";

export interface BucketForm {
    kind: BucketKind;
    /** R2's: the Cloudflare account the bucket is in. */
    accountId: string;
    /** Another store's: its S3 endpoint. */
    endpoint: string;
    bucket: string;
    accessKeyId: string;
    secretAccessKey: string;
    /** Another store's; empty leaves the server's default. */
    region: string;
}

export const emptyBucketForm: BucketForm = { kind: "r2", accountId: "", endpoint: "", bucket: "", accessKeyId: "", secretAccessKey: "", region: "" };

/** Where Cloudflare makes R2's API tokens, in whichever account the person is signed in to. */
export const r2TokensPage = "https://dash.cloudflare.com/?to=/:account/r2/api-tokens";

/** The S3 endpoint of a Cloudflare account's R2 buckets. */
export function r2Endpoint(accountId: string): string {
    return `https://${accountId.trim().toLowerCase()}.r2.cloudflarestorage.com`;
}

/** The request to send, or null while a field it needs is empty. */
export function connectRequest(form: BucketForm): ConnectStoreRequest | null {
    const endpoint = form.kind === "r2" ? (form.accountId.trim() === "" ? "" : r2Endpoint(form.accountId)) : form.endpoint.trim().replace(/\/+$/, "");
    const request: ConnectStoreRequest = { endpoint, bucket: form.bucket.trim(), accessKeyId: form.accessKeyId.trim(), secretAccessKey: form.secretAccessKey.trim() };
    if (Object.values(request).some((value) => value === "")) return null;
    if (form.kind === "s3" && form.region.trim() !== "") request.region = form.region.trim();
    return request;
}
