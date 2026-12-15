// Presigned links to an S3-compatible bucket: AWS Signature Version 4 in the query, checked against the example in AWS's own documentation.

import { describe, expect, it } from "vitest";
import { base64Sha256, hexSha256, presign, s3Presign } from "../src/presign";

describe("presign", () => {
    it("signs AWS's documented example of a presigned GET", async () => {
        // "Authenticating Requests: Using Query Parameters (AWS Signature Version 4)", Amazon S3's API reference.
        const url = await presign({
            method: "GET",
            url: "https://examplebucket.s3.amazonaws.com/test.txt",
            region: "us-east-1",
            service: "s3",
            accessKeyId: "AKIAIOSFODNN7EXAMPLE",
            secretAccessKey: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            expiresSeconds: 86400,
            now: new Date(Date.UTC(2013, 4, 24)),
        });
        expect(new URL(url).searchParams.get("X-Amz-Signature")).toBe("aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404");
    });

    it("points at the bucket on the store's endpoint, in its region, and signs the headers the request must send", async () => {
        const credentials = { endpoint: "https://my-store.example", bucket: "my-bucket", accessKeyId: "my-key-id", secretAccessKey: "my-secret", region: "my-region" };
        const checksum = base64Sha256("ab".repeat(32));
        const link = new URL(await s3Presign(credentials, "PUT", "files/abc", { query: { partNumber: "2", uploadId: "an upload" }, headers: { "x-amz-checksum-sha256": checksum }, expiresSeconds: 60, now: new Date(Date.UTC(2026, 0, 1)) }));
        expect([link.origin, link.pathname]).toEqual([credentials.endpoint, `/${credentials.bucket}/files/abc`]);
        expect([link.searchParams.get("partNumber"), link.searchParams.get("uploadId"), link.searchParams.get("X-Amz-SignedHeaders")]).toEqual(["2", "an upload", "host;x-amz-checksum-sha256"]);
        expect(link.searchParams.get("X-Amz-Credential")?.split("/")).toEqual([credentials.accessKeyId, "20260101", credentials.region, "s3", "aws4_request"]);
    });

    it("keeps an endpoint's port, which the signed host header carries", async () => {
        const credentials = { endpoint: "http://192.0.2.10:9000", bucket: "my-bucket", accessKeyId: "my-key-id", secretAccessKey: "my-secret", region: "auto" };
        expect(new URL(await s3Presign(credentials, "GET", "files/abc", { expiresSeconds: 60, now: new Date() })).origin).toBe(credentials.endpoint);
    });

    it("turns a sha256 into the base64 of x-amz-checksum-sha256, and back", () => {
        const sha256 = "0123456789abcdef".repeat(4);
        expect(atob(base64Sha256(sha256)).length).toBe(32);
        expect(hexSha256(base64Sha256(sha256))).toBe(sha256);
    });
});
