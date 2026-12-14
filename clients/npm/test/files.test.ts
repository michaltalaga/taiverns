import { mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { pathToFileURL } from "node:url";
import type { CompleteUploadRequest, UploadResponse } from "@taiverns/shared";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { Api, refusal, TaivernsError } from "../src/api";
import { type DownloadRetries, downloadFile, fetchFile, fetchSha256, partAttempts, sha256Of, uploadFile, waitAfter } from "../src/files";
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

    it("completes a plan for a store that needs no ETags, such as OneDrive, with none", async () => {
        const bytes = bytesOf(10_000);
        const asked = planOf(bytes.length, 3000, true);
        const { fetch, seen } = serving({ ...asked, upload: { ...asked.upload!, etags: false } }, (request) => (request.url.host === "bucket.test" ? new Response(null, { status: 202 }) : json({}, 201)));

        expect(await uploadFile(apiWith(fetch), new Blob([bytes]), "x")).toBe(true);

        const completed = JSON.parse(new TextDecoder().decode(seen.at(-1)!.body)) as CompleteUploadRequest;
        expect(completed.parts.map((part) => part.etag)).toEqual(asked.upload!.parts.map(() => ""));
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

describe("downloads over a network that breaks", () => {
    const bytes = bytesOf(50_000, 5);
    const quick: DownloadRetries = { tries: 3, stallAfterMs: 100, firstWaitMs: 1, longestWaitMs: 4 };
    const requestOf = (headers: Record<string, string>): [string, RequestInit] => ["http://taiverns.test/pools/my-pool/files/x", { headers }];

    /** How a try's answer ends: whole when `after` is null, else broken off, or gone silent until its request is aborted, after that many bytes. */
    type Cut = { after: number | null; silent?: boolean };

    /** A server holding the bytes that honours a Range, whose answers end as `cut` says for each try; and the Range each try asked from. */
    function serving(cut: (attempt: number) => Cut) {
        const ranges: (number | null)[] = [];
        const fetch = async (_url: string | URL | Request, init?: RequestInit) => {
            const range = /^bytes=(\d+)-$/.exec(new Headers(init?.headers).get("Range") ?? "");
            const from = range === null ? 0 : Number(range[1]);
            const how = cut(ranges.length);
            ranges.push(range === null ? null : from);
            const rest = bytes.slice(from);
            const status = from > 0 ? 206 : 200;
            if (how.after === null || how.after >= rest.length) return new Response(rest, { status });
            let unsent: Uint8Array<ArrayBuffer> | null = how.after > 0 ? rest.slice(0, how.after) : null;
            const body = new ReadableStream<Uint8Array>({
                // The bytes first, then, on the next read, the break: as fetch does, an abort errors the body, and a reset connection errors it with a TypeError.
                pull(controller) {
                    if (unsent !== null) {
                        controller.enqueue(unsent);
                        unsent = null;
                    } else if (how.silent !== true) controller.error(new TypeError("terminated"));
                    else return new Promise<void>((ended) => init?.signal?.addEventListener("abort", () => ended(controller.error(init.signal?.reason)), { once: true }));
                },
            });
            return new Response(body, { status });
        };
        return { fetch: fetch as typeof globalThis.fetch, ranges };
    }

    it("goes on from where a connection that broke off stopped", async () => {
        const destination = join(folder, "broken.bin");
        const { fetch, ranges } = serving((attempt) => ({ after: attempt === 0 ? 20_000 : null }));

        await downloadFile(fetch, requestOf, await webCryptoSha256(bytes), destination, { retries: quick });

        expect(new Uint8Array(await readFile(destination))).toEqual(bytes);
        expect(ranges).toEqual([null, 20_000]);
    });

    it("takes a connection that goes silent as broken, and goes on", async () => {
        const destination = join(folder, "silent.bin");
        const { fetch, ranges } = serving((attempt) => ({ after: attempt === 0 ? 15_000 : null, silent: true }));

        await downloadFile(fetch, requestOf, await webCryptoSha256(bytes), destination, { retries: quick });

        expect(new Uint8Array(await readFile(destination))).toEqual(bytes);
        expect(ranges).toEqual([null, 15_000]);
    });

    it("starts the count of tries again after each try that brings bytes", async () => {
        const destination = join(folder, "pieces.bin");
        const { fetch, ranges } = serving(() => ({ after: bytes.length / 10 }));

        await downloadFile(fetch, requestOf, await webCryptoSha256(bytes), destination, { retries: quick });

        expect(new Uint8Array(await readFile(destination))).toEqual(bytes);
        expect(ranges.length).toBeGreaterThan(quick.tries);
    });

    it("gives up after the tries in a row that brought nothing, with the server's last answer", async () => {
        const { fetch, seen } = fakeFetch(() => new Response("busy", { status: 503 }));

        await expect(downloadFile(fetch, requestOf, "x", join(folder, "busy.bin"), { retries: quick })).rejects.toMatchObject({ status: 503 });

        expect(seen).toHaveLength(quick.tries);
    });

    it("gives up on a connection that stays silent", async () => {
        const { fetch, ranges } = serving(() => ({ after: 0, silent: true }));

        await expect(downloadFile(fetch, requestOf, "x", join(folder, "stalled.bin"), { retries: quick })).rejects.toThrow();

        expect(ranges).toHaveLength(quick.tries);
    });

    it("doesn't try a refusal again", async () => {
        const { fetch, seen } = fakeFetch(() => new Response("no", { status: 403 }));

        await expect(downloadFile(fetch, requestOf, "x", join(folder, "refused.bin"), { retries: quick })).rejects.toMatchObject({ status: 403 });

        expect(seen).toHaveLength(1);
    });

    it("stops at once when asked, keeping the bytes for the next try", async () => {
        const destination = join(folder, "stopped.bin");
        const { fetch, ranges } = serving(() => ({ after: 12_000, silent: true }));
        const stop = new AbortController();

        await expect(downloadFile(fetch, requestOf, "x", destination, { signal: stop.signal, onProgress: (held) => held >= 12_000 && stop.abort() })).rejects.toThrow();

        expect(ranges).toHaveLength(1);
        expect((await stat(`${destination}.partial`)).size).toBe(12_000);
    });

    it("reads a small file into memory, or hashes it as it comes, the same way", async () => {
        const { fetch, ranges } = serving((attempt) => ({ after: attempt % 2 === 0 ? 7_000 : null }));

        const read = await fetchFile(fetch, requestOf, await webCryptoSha256(bytes), { retries: quick });
        const hashed = await fetchSha256(fetch, requestOf, { retries: quick });

        expect(read).toEqual(bytes);
        expect(hashed).toBe(await webCryptoSha256(bytes));
        expect(ranges).toEqual([null, 7_000, null, 7_000]);
    });

    it("waits twice as long after each try that brought nothing, up to the longest wait", () => {
        const retries: DownloadRetries = { tries: 10, stallAfterMs: 60_000, firstWaitMs: 1000, longestWaitMs: 8000 };

        expect([1, 2, 3, 4, 5].map((silent) => waitAfter(retries, silent))).toEqual([1000, 2000, 4000, 8000, 8000]);
    });
});
