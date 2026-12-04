// A pool's own bucket, over the S3 API: S3Store's calls against a bucket in memory, and the file routes over it.

import type { UploadResponse } from "@taiverns/shared";
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { BoardError } from "../src/errors";
import type { FileStore } from "../src/file-store";
import { type FileServices, fileKey, handleFiles } from "../src/files";
import { probeStore, S3Store } from "../src/s3-store";
import { FakeS3 } from "./fake-s3";
import { expectJson, newPatron, origin, type Patron, poolObject, sha256Of } from "./helpers";

const bytes = (text: string) => new TextEncoder().encode(text);
const stream = (body: Uint8Array) => new Blob([body]).stream();
const now = () => new Date();

async function refusal(promise: Promise<unknown>): Promise<BoardError> {
    const error = await promise.then(() => null, (thrown: unknown) => thrown);
    expect(error).toBeInstanceOf(BoardError);
    return error as BoardError;
}

describe("S3Store", () => {
    it("stores, finds and serves an object, with its sha256", async () => {
        const fake = new FakeS3();
        const store = new S3Store(fake.credentials, fake.fetch, now);
        const body = bytes("the bytes of an input image");
        const sha256 = await sha256Of(body);
        await store.put("files/a", stream(body), sha256, body.length);
        expect(await store.head("files/a")).toEqual({ size: body.length, sha256 });
        expect(new Uint8Array(await new Response((await store.get("files/a", null))!.body).arrayBuffer())).toEqual(body);
        expect(new Uint8Array(await new Response((await store.get("files/a", { offset: 4, length: 5 }))!.body).arrayBuffer())).toEqual(body.slice(4, 9));
        await store.delete("files/a");
        expect([await store.head("files/a"), await store.get("files/a", null)]).toEqual([null, null]);
    });

    it("refuses bytes that don't have their sha256, and keeps none", async () => {
        const fake = new FakeS3();
        const body = bytes("the bytes of an input image");
        const error = await refusal(new S3Store(fake.credentials, fake.fetch, now).put("files/a", stream(body), await sha256Of(bytes("other bytes")), body.length));
        expect([error.code, fake.objects.size]).toEqual(["hashMismatch", 0]);
    });

    it("puts parts together in order, whichever way their ETags are quoted", async () => {
        const fake = new FakeS3();
        const store = new S3Store(fake.credentials, fake.fetch, now);
        const [first, second] = [bytes("the first part, "), bytes("and the second")];
        const uploadId = await store.createUpload("files/a");
        const etag2 = await store.uploadPart("files/a", uploadId, 2, stream(second), second.length);
        const etag1 = await store.uploadPart("files/a", uploadId, 1, stream(first), first.length);
        const size = await store.completeUpload("files/a", uploadId, [{ partNumber: 1, etag: `"${etag1}"` }, { partNumber: 2, etag: etag2 }]);
        expect(size).toBe(first.length + second.length);
        expect(fake.objects.get("files/a")!.bytes).toEqual(new Uint8Array([...first, ...second]));
        expect((await store.head("files/a"))!.sha256).toBeNull();
    });

    it("refuses parts it wasn't sent, even when the bucket says so in a 200", async () => {
        const fake = new FakeS3();
        const store = new S3Store(fake.credentials, fake.fetch, now);
        const uploadId = await store.createUpload("files/a");
        await store.uploadPart("files/a", uploadId, 1, stream(bytes("a part")), 6);
        expect((await refusal(store.completeUpload("files/a", uploadId, [{ partNumber: 1, etag: "not the part's" }]))).code).toBe("invalid");

        // S3 may answer the complete with 200 and only then fail.
        const failsLate = new S3Store(fake.credentials, async (request) => (new URL(request.url).searchParams.has("uploadId") && request.method === "POST" ? new Response("<Error><Code>InternalError</Code></Error>") : fake.fetch(request)), now);
        expect((await refusal(failsLate.completeUpload("files/a", uploadId, [{ partNumber: 1, etag: "any" }]))).code).toBe("invalid");
        expect(fake.objects.has("files/a")).toBe(false);
    });

    it("signs links for the bucket, which work without the server", async () => {
        const fake = new FakeS3();
        const store = new S3Store(fake.credentials, fake.fetch, now);
        const body = bytes("the bytes of an input image");
        const sha256 = await sha256Of(body);
        const put = await store.links.singlePut("files/a", sha256, 60);
        expect((await fake.fetch(new Request(put.url, { method: "PUT", headers: put.headers, body }))).ok).toBe(true);
        expect(new Uint8Array(await (await fake.fetch(new Request(await store.links.get("files/a", 60)))).arrayBuffer())).toEqual(body);

        const part = new URL(await store.links.partPut("files/b", "an upload", 3, 60));
        expect([part.origin, part.searchParams.get("partNumber"), part.searchParams.get("uploadId")]).toEqual([fake.credentials.endpoint, "3", "an upload"]);
    });

    it("says what a bucket answered when it refuses, or that it couldn't be reached", async () => {
        const fake = new FakeS3();
        const store = new S3Store(fake.credentials, fake.fetch, now);
        fake.refuse = { status: 403, code: "MyRefusal", message: "my reason" };
        const refused = await refusal(store.createUpload("files/a"));
        expect([refused.code, refused.message.includes(fake.refuse.code), refused.message.includes(fake.refuse.message)]).toEqual(["storeUnreachable", true, true]);
        fake.refuse = null;
        fake.unreachable = "my failure";
        const unreachable = await refusal(store.head("files/a"));
        expect([unreachable.code, unreachable.message.includes(fake.unreachable)]).toEqual(["storeUnreachable", true]);
    });
});

describe("probeStore", () => {
    it("puts one object in the bucket and deletes it again", async () => {
        const fake = new FakeS3();
        await probeStore(fake.credentials, fake.fetch, now);
        const [put, deleted] = fake.calls();
        expect([put![0], deleted![0], deleted![1], put![1].startsWith("probes/")]).toEqual(["PUT", "DELETE", put![1], true]);
        expect(fake.objects.size).toBe(0);
    });

    it("refuses a bucket that doesn't exist, a key the bucket doesn't know, and an endpoint that can't be reached", async () => {
        const fake = new FakeS3();
        for (const credentials of [{ ...fake.credentials, bucket: "another-bucket" }, { ...fake.credentials, accessKeyId: "another-key" }, { ...fake.credentials, endpoint: "https://another-store.test" }]) {
            expect([credentials, (await refusal(probeStore(credentials, fake.fetch, now))).code]).toEqual([credentials, "storeUnreachable"]);
        }
        expect(fake.objects.size).toBe(0);
    });
});

describe("a pool's files in its own bucket", () => {
    /** The file routes over the fake bucket, as the Cloudflare Worker serves them once the pool's owner connected it. Uploads go in parts above 16 bytes, of 8. */
    function routes(patron: Patron, fake: FakeS3, store?: () => Promise<FileStore>) {
        const services: FileServices = {
            store: store ?? (async () => new S3Store(fake.credentials, fake.fetch, now)),
            directory: env.DIRECTORY.get(env.DIRECTORY.idFromName("directory")),
            pool: poolObject(patron.pool.id),
            overrides: { singleMaxBytes: 16, partBytes: 8 },
            now,
        };
        return (method: string, url: string, init: { key?: string; body?: BodyInit; headers?: Record<string, string> } = {}) => {
            const request = new Request(new URL(url, origin), { method, headers: { ...init.headers, ...(init.key === undefined ? {} : { Authorization: `Bearer ${init.key}` }) }, body: init.body });
            const [, poolId, , sha256, ...rest] = new URL(request.url).pathname.split("/").filter((segment) => segment !== "");
            return handleFiles(request, poolId!, sha256 ?? null, rest, services);
        };
    }

    async function plan(send: ReturnType<typeof routes>, patron: Patron, body: Uint8Array): Promise<UploadResponse> {
        const response = await send("POST", `/pools/${patron.pool.id}/files`, { key: patron.client.secret, body: JSON.stringify({ sha256: await sha256Of(body), size: body.length }) });
        expect(response.status).toBe(200);
        return response.json();
    }

    it("hands out links to the bucket, and holds the file once the bytes are there", async () => {
        const patron = await newPatron();
        const fake = new FakeS3();
        const send = routes(patron, fake);
        const body = bytes("a small file");
        const { upload } = await plan(send, patron, body);
        const [part] = upload!.parts;
        expect(new URL(part!.url).origin).toBe(fake.credentials.endpoint);
        expect((await send("POST", upload!.complete!.url)).status).toBe(400);
        expect((await fake.fetch(new Request(part!.url, { method: "PUT", headers: part!.headers, body }))).ok).toBe(true);
        expect((await send("POST", upload!.complete!.url)).status).toBe(201);

        const file = `/pools/${patron.pool.id}/files/${await sha256Of(body)}`;
        expect(new Uint8Array(await (await send("GET", file, { key: patron.worker.secret })).arrayBuffer())).toEqual(body);
        const redirect = await send("GET", `${file}?redirect=1`, { key: patron.worker.secret });
        expect(redirect.status).toBe(302);
        expect(new Uint8Array(await (await fake.fetch(new Request(redirect.headers.get("Location")!))).arrayBuffer())).toEqual(body);
        expect((await plan(send, patron, body)).exists).toBe(true);
    });

    it("uploads a bigger file in parts, straight to the bucket", async () => {
        const patron = await newPatron();
        const fake = new FakeS3();
        const send = routes(patron, fake);
        const body = bytes("a file bigger than one part of eight bytes");
        const { upload } = await plan(send, patron, body);
        expect(upload!.parts.length).toBe(Math.ceil(body.length / 8));
        const etags = [];
        for (const part of [...upload!.parts].reverse()) {
            const sent = await fake.fetch(new Request(part.url, { method: "PUT", headers: part.headers, body: body.slice(part.offset, part.offset + part.length) }));
            etags.push({ partNumber: Number(new URL(part.url).searchParams.get("partNumber")), etag: sent.headers.get("ETag")! });
        }
        expect((await send("POST", upload!.complete!.url, { body: JSON.stringify({ parts: etags }) })).status).toBe(201);
        expect(fake.objects.get(fileKey(await sha256Of(body)))!.bytes).toEqual(body);
    });

    it("uploads a file again that the pool holds but its bucket lacks, as after its owner connected another", async () => {
        const patron = await newPatron();
        const before = new FakeS3();
        const body = bytes("a small file");
        const { upload } = await plan(routes(patron, before), patron, body);
        await before.fetch(new Request(upload!.parts[0]!.url, { method: "PUT", headers: upload!.parts[0]!.headers, body }));
        expect((await routes(patron, before)("POST", upload!.complete!.url)).status).toBe(201);

        const after = new FakeS3({ ...before.credentials, bucket: "another-bucket" });
        const again = await plan(routes(patron, after), patron, body);
        expect([again.exists, new URL(again.upload!.parts[0]!.url).pathname.split("/")[1]]).toEqual([false, after.credentials.bucket]);
    });

    it("asks for the pool's store only once the key or the pool is known", async () => {
        const patron = await newPatron();
        let asked = 0;
        const send = routes(patron, new FakeS3(), async () => {
            asked++;
            throw new Error("The store was asked for.");
        });
        const sha256 = await sha256Of(bytes("a small file"));
        expect((await send("PUT", `/pools/a-made-up-pool/files/${sha256}?token=upload_made-up`)).status).toBe(401);
        expect((await send("GET", `/pools/${patron.pool.id}/files/${sha256}`, { key: "a made-up key" })).status).toBe(401);
        expect((await send("GET", `/pools/${patron.pool.id}/files/${sha256}`, { key: patron.worker.secret })).status).toBe(404);
        expect(asked).toBe(0);
        await expectJson(404, "GET", `/pools/${patron.pool.id}/store`, patron.key.secret);
    });
});
