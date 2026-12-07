import { mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { pathToFileURL } from "node:url";
import type { CompleteUploadRequest, UploadResponse } from "@taiverns/shared";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { Api, refusal, TaivernsError } from "../src/api";
import { downloadFile, partAttempts, sha256Of, uploadFile } from "../src/files";
import { bytesOf, fakeFetch, type Handler, json, webCryptoSha256 } from "./fakes";

let folder: string;

beforeEach(async () => {
    folder = await mkdtemp(join(tmpdir(), "taiverns-client-"));
});

afterEach(async () => {
    await rm(folder, { recursive: true, force: true });
});

const server = new URL("http://taiverns.test/");
const apiWith = (fetch: typeof globalThis.fetch) => new Api(server, "my-pool", "my-key", fetch, undefined);

describe("hashing", () => {
    it("gives every form of the same bytes the same sha256, WebCrypto's", async () => {
        const bytes = bytesOf(300_000);
        const path = join(folder, "a picture.webp");
        await writeFile(path, bytes);

        const hashes = await Promise.all([sha256Of(path), sha256Of(pathToFileURL(path)), sha256Of(new Blob([bytes])), sha256Of(bytes)]);

        expect(new Set(hashes)).toEqual(new Set([await webCryptoSha256(bytes)]));
    });
});

describe("uploads", () => {
    /** A plan of parts, cut from `size` bytes as the server cuts them, each to a URL of its own. */
    function planOf(size: number, partBytes: number, complete: boolean): UploadResponse {
        const parts = [];
        for (let offset = 0, number = 1; offset < size; offset += partBytes, number++) parts.push({ method: "PUT" as const, url: `http://bucket.test/part/${number}`, headers: { "Content-Type": "application/octet-stream", "x-amz-checksum-sha256": `part-${number}` }, offset, length: Math.min(partBytes, size - offset) });
        return { sha256: "irrelevant", exists: false, upload: { parts, complete: complete ? { method: "POST", url: "http://taiverns.test/complete?token=t", headers: {} } : null, expiresAt: "2026-12-08T00:00:00.000Z" } };
    }

    /** A server that answers the request to upload with `asked`, each part with `part`, and the complete with 201. */
    function serving(asked: UploadResponse, part: Handler) {
        return fakeFetch((request) => {
            if (request.url.pathname === "/pools/my-pool/files") return json(asked);
            if (request.url.host === "bucket.test") return part(request);
            if (request.url.pathname === "/complete") return json({}, 201);
            throw new Error(`Unexpected ${request.method} ${request.url}`);
        });
    }

    const etagOfPart = (url: URL) => `"etag-${url.pathname.split("/").pop()}"`;

    it("sends nothing when the pool holds the file", async () => {
        const { fetch, seen } = serving({ sha256: "x", exists: true, upload: null }, () => json({}));

        const sent = await uploadFile(apiWith(fetch), new Blob([bytesOf(10)]), "x");

        expect(sent).toBe(false);
        expect(seen.map((request) => request.url.pathname)).toEqual(["/pools/my-pool/files"]);
    });

    it("asks with the file's sha256 and size, with the key", async () => {
        const bytes = bytesOf(1234);
        const sha256 = await webCryptoSha256(bytes);
        const { fetch, seen } = serving({ sha256, exists: true, upload: null }, () => json({}));

        await uploadFile(apiWith(fetch), new Blob([bytes]), sha256);

        expect(JSON.parse(new TextDecoder().decode(seen[0]!.body))).toEqual({ sha256, size: bytes.length });
        expect(seen[0]!.headers.get("Authorization")).toBe("Bearer my-key");
    });

    it("sends each part's own bytes with the plan's headers and no key, then completes with their ETags in order", async () => {
        const bytes = bytesOf(10_000);
        const asked = planOf(bytes.length, 3000, true);
        const { fetch, seen } = serving(asked, (request) => new Response(null, { headers: { ETag: etagOfPart(request.url) } }));

        await uploadFile(apiWith(fetch), new Blob([bytes]), "x");

        const parts = seen.filter((request) => request.url.host === "bucket.test");
        expect(parts.map((request) => request.body)).toEqual(asked.upload!.parts.map((part) => bytes.slice(part.offset, part.offset + part.length)));
        expect(parts.map((request) => request.headers.get("x-amz-checksum-sha256"))).toEqual(asked.upload!.parts.map((part) => part.headers["x-amz-checksum-sha256"]));
        expect(parts.every((request) => request.headers.get("Authorization") === null)).toBe(true);
        const completed = JSON.parse(new TextDecoder().decode(seen.at(-1)!.body)) as CompleteUploadRequest;
        expect(completed.parts).toEqual(parts.map((request, index) => ({ partNumber: index + 1, etag: etagOfPart(request.url) })));
    });

    it("takes a part's ETag from the server's JSON when no header shows it", async () => {
        const asked = planOf(10, 10, true);
        const { fetch, seen } = serving(asked, (request) => json({ etag: etagOfPart(request.url) }));

        await uploadFile(apiWith(fetch), new Blob([bytesOf(10)]), "x");

        expect((JSON.parse(new TextDecoder().decode(seen.at(-1)!.body)) as CompleteUploadRequest).parts).toEqual([{ partNumber: 1, etag: etagOfPart(new URL(asked.upload!.parts[0]!.url)) }]);
    });

    it("ends a plan with no call to complete it at its one request, which needs no ETag", async () => {
        const { fetch, seen } = serving(planOf(10, 10, false), () => json({}, 201));

        const sent = await uploadFile(apiWith(fetch), new Blob([bytesOf(10)]), "x");

        expect(sent).toBe(true);
        expect(seen.map((request) => request.url.host)).toEqual(["taiverns.test", "bucket.test"]);
    });

    it("refuses to complete a plan whose part showed no ETag", async () => {
        const { fetch, seen } = serving(planOf(10, 10, true), () => new Response(null));

        await expect(uploadFile(apiWith(fetch), new Blob([bytesOf(10)]), "x")).rejects.toThrow();
        expect(seen.some((request) => request.url.pathname === "/complete")).toBe(false);
    });

    it("tries a part again when the network or the store fails it, and gives up after its attempts", async () => {
        let failures = partAttempts - 1;
        const flaky = serving(planOf(10, 10, true), (request) => {
            if (failures-- > 0) {
                if (failures % 2 === 0) throw new TypeError("fetch failed");
                return new Response("busy", { status: 503 });
            }
            return new Response(null, { headers: { ETag: etagOfPart(request.url) } });
        });
        await uploadFile(apiWith(flaky.fetch), new Blob([bytesOf(10)]), "x");

        const broken = serving(planOf(10, 10, true), () => {
            throw new TypeError("fetch failed");
        });
        await expect(uploadFile(apiWith(broken.fetch), new Blob([bytesOf(10)]), "x")).rejects.toThrow(TypeError);

        expect(flaky.seen.filter((request) => request.url.host === "bucket.test")).toHaveLength(partAttempts);
        expect(broken.seen.filter((request) => request.url.host === "bucket.test")).toHaveLength(partAttempts);
    });

    it("doesn't try again a part the store refused, and says what it answered", async () => {
        const message = "The request signature we calculated does not match";
        const { fetch, seen } = serving(planOf(10, 10, true), () => new Response(`<?xml version="1.0"?><Error><Code>SignatureDoesNotMatch</Code><Message>${message}</Message></Error>`, { status: 403 }));

        const failure = await uploadFile(apiWith(fetch), new Blob([bytesOf(10)]), "x").catch((error: unknown) => error);

        expect(failure).toBeInstanceOf(TaivernsError);
        expect(failure).toMatchObject({ status: 403, code: null, message });
        expect(seen.filter((request) => request.url.host === "bucket.test")).toHaveLength(1);
    });
});

describe("refusals", () => {
    it("reads the server's error code and message", () => {
        const body = { error: { code: "notFound", message: "There is no such job." } };

        expect(refusal(404, JSON.stringify(body))).toMatchObject({ status: 404, ...body.error });
    });
});

describe("downloads", () => {
    const bytes = bytesOf(5000, 3);

    /** A server holding `held` that honours a Range, unless told not to. */
    function holding(held: Uint8Array, honoursRange = true) {
        return fakeFetch((request) => {
            const range = /^bytes=(\d+)-$/.exec(request.headers.get("Range") ?? "");
            if (range === null || !honoursRange) return new Response(held as Uint8Array<ArrayBuffer>);
            const from = Number(range[1]);
            if (from >= held.length) return new Response(null, { status: 416 });
            return new Response(held.slice(from) as Uint8Array<ArrayBuffer>, { status: 206 });
        });
    }

    const requestOf = (headers: Record<string, string>): [string, RequestInit] => ["http://taiverns.test/pools/my-pool/files/x", { headers }];

    it("writes the file and leaves no partial file behind", async () => {
        const destination = join(folder, "out", "a picture.webp");
        const { fetch } = holding(bytes);
        const heard: number[] = [];

        await downloadFile(fetch, requestOf, await webCryptoSha256(bytes), destination, { onProgress: (written) => heard.push(written) });

        expect(new Uint8Array(await readFile(destination))).toEqual(bytes);
        await expect(stat(`${destination}.partial`)).rejects.toThrow();
        expect(heard.at(-1)).toBe(bytes.length);
    });

    it("resumes from what an earlier try left, with a Range", async () => {
        const destination = join(folder, "resumed.bin");
        const kept = 1234;
        await writeFile(`${destination}.partial`, bytes.slice(0, kept));
        const { fetch, seen } = holding(bytes);

        await downloadFile(fetch, requestOf, await webCryptoSha256(bytes), destination);

        expect(seen[0]!.headers.get("Range")).toBe(`bytes=${kept}-`);
        expect(new Uint8Array(await readFile(destination))).toEqual(bytes);
    });

    it("starts over when the server ignores the Range", async () => {
        const destination = join(folder, "restarted.bin");
        await writeFile(`${destination}.partial`, bytes.slice(0, 1000));
        const { fetch } = holding(bytes, false);

        await downloadFile(fetch, requestOf, await webCryptoSha256(bytes), destination);

        expect(new Uint8Array(await readFile(destination))).toEqual(bytes);
    });

    it("takes a partial file that already holds it all, when the Range is past its end", async () => {
        const destination = join(folder, "whole.bin");
        await writeFile(`${destination}.partial`, bytes);
        const { fetch, seen } = holding(bytes);

        await downloadFile(fetch, requestOf, await webCryptoSha256(bytes), destination);

        expect(seen).toHaveLength(1);
        expect(new Uint8Array(await readFile(destination))).toEqual(bytes);
    });

    it("deletes bytes that don't have the hash, and keeps no file", async () => {
        const destination = join(folder, "wrong.bin");
        const { fetch } = holding(bytes);

        await expect(downloadFile(fetch, requestOf, await webCryptoSha256(bytesOf(10)), destination)).rejects.toThrow();

        await expect(stat(destination)).rejects.toThrow();
        await expect(stat(`${destination}.partial`)).rejects.toThrow();
    });

    it("throws the server's refusal", async () => {
        const body = { error: { code: "notFound", message: "The pool holds no such file." } };
        const { fetch } = fakeFetch(() => json(body, 404));

        await expect(downloadFile(fetch, requestOf, "x", join(folder, "missing.bin"))).rejects.toMatchObject({ status: 404, ...body.error });
    });
});
