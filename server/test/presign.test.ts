// Presigned R2 links: AWS Signature Version 4 in the query, checked against the example in AWS's own documentation.

import { describe, expect, it } from "vitest";
import type { Env } from "../src/env";
import { fileSettings } from "../src/files";
import { base64Sha256, presign, r2Presign } from "../src/presign";

describe("presign", () => {
    it("signs AWS's documented example of a presigned GET", async () => {
        // "Authenticating Requests: Using Query Parameters (AWS Signature Version 4)", Amazon S3's API reference.
        const url = await presign({
            method: "GET", url: "https://examplebucket.s3.amazonaws.com/test.txt", region: "us-east-1", service: "s3", accessKeyId: "AKIAIOSFODNN7EXAMPLE", secretAccessKey: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            expiresSeconds: 86400, now: new Date(Date.UTC(2013, 4, 24)),
        });
        expect(new URL(url).searchParams.get("X-Amz-Signature")).toBe("aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404");
    });

    it("points at the bucket on R2's S3 endpoint, and signs the headers the request must send", async () => {
        const credentials = { accountId: "my-account", accessKeyId: "my-key-id", secretAccessKey: "my-secret", bucket: "my-bucket" };
        const checksum = base64Sha256("ab".repeat(32));
        const link = new URL(await r2Presign(credentials, "PUT", "files/abc", { query: { partNumber: "2", uploadId: "an upload" }, headers: { "x-amz-checksum-sha256": checksum }, expiresSeconds: 60, now: new Date(Date.UTC(2026, 0, 1)) }));
        expect([link.host, link.pathname]).toEqual([`${credentials.accountId}.r2.cloudflarestorage.com`, `/${credentials.bucket}/files/abc`]);
        expect([link.searchParams.get("partNumber"), link.searchParams.get("uploadId"), link.searchParams.get("X-Amz-SignedHeaders")]).toEqual(["2", "an upload", "host;x-amz-checksum-sha256"]);
        expect(atob(checksum).length).toBe(32);
    });

    it("presigns only with all three of R2's credentials", () => {
        const env = { R2_ACCOUNT_ID: "my-account", R2_ACCESS_KEY_ID: "my-key-id", R2_SECRET_ACCESS_KEY: "my-secret" } as Env;
        expect(fileSettings(env).r2).not.toBeNull();
        expect(fileSettings({ ...env, R2_SECRET_ACCESS_KEY: undefined }).r2).toBeNull();
        expect(fileSettings(env).singleMaxBytes).toBeGreaterThan(fileSettings({} as Env).singleMaxBytes);
    });
});
