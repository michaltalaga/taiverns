// Files by sha256: the upload link, R2's check of the hash, files held per pool, and jobs that name files.

import type { ErrorResponse, Job, UploadPart, UploadResponse } from "@taiverns/shared";
import { listDurableObjectIds } from "cloudflare:test";
import { env, exports } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { adminKey, call, callJson, expectJson, newPatron, origin, type Patron, record, TestWorker, useManualClock } from "./helpers";

async function sha256Of(bytes: Uint8Array): Promise<string> {
    const digest = await crypto.subtle.digest("SHA-256", bytes);
    return [...new Uint8Array(digest)].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

/** Sends the request an upload link describes, as a client would: with no key. */
function upload(link: Pick<UploadPart, "method" | "url" | "headers">, bytes: Uint8Array): Promise<Response> {
    return exports.default.fetch(new Request(link.url, { method: link.method, headers: { ...link.headers, "Content-Length": String(bytes.length) }, body: bytes }));
}

/** Asks the patron's pool for an upload link and sends the bytes through it. */
async function uploadTo(patron: Patron, bytes: Uint8Array): Promise<string> {
    const sha256 = await sha256Of(bytes);
    const asked = await expectJson<UploadResponse>(200, "POST", `/pools/${patron.pool.id}/files`, patron.client.secret, { sha256, size: bytes.length });
    expect((await upload(asked.upload!.parts[0]!, bytes)).status).toBe(201);
    return sha256;
}

const photo = new TextEncoder().encode("the bytes of an input image");

describe("files", () => {
    it("gives an upload link for a file the pool lacks, stores the bytes, and serves them by hash", async () => {
        const patron = await newPatron();
        const files = `/pools/${patron.pool.id}/files`;
        const sha256 = await sha256Of(photo);
        expect((await call("HEAD", `${files}/${sha256}`, patron.client.secret)).status).toBe(404);

        const asked = await expectJson<UploadResponse>(200, "POST", files, patron.client.secret, { sha256, size: photo.length });
        expect(asked.exists).toBe(false);
        expect(asked.upload!.parts[0]!.method).toBe("PUT");
        const link = new URL(asked.upload!.parts[0]!.url);
        expect([link.origin + link.pathname, link.searchParams.has("token")]).toEqual([`${origin}${files}/${sha256}`, true]);
        expect((await upload(asked.upload!.parts[0]!, photo)).status).toBe(201);

        const head = await call("HEAD", `${files}/${sha256}`, patron.worker.secret);
        expect([head.status, head.headers.get("Content-Length")]).toEqual([200, String(photo.length)]);
        const download = await call("GET", `${files}/${sha256}`, patron.worker.secret);
        expect(new Uint8Array(await download.arrayBuffer())).toEqual(photo);
        expect(await expectJson<UploadResponse>(200, "POST", files, patron.client.secret, { sha256, size: photo.length })).toEqual({ sha256, exists: true, upload: null });
    });

    it("refuses bytes that don't have the hash the link is for", async () => {
        const patron = await newPatron();
        const files = `/pools/${patron.pool.id}/files`;
        const sha256 = await sha256Of(photo);
        const forged = new TextEncoder().encode("other bytes under that hash");
        const asked = await expectJson<UploadResponse>(200, "POST", files, patron.client.secret, { sha256, size: forged.length });
        const refused = await upload(asked.upload!.parts[0]!, forged);
        expect(refused.status).toBe(400);
        expect(((await refused.json()) as ErrorResponse).error.code).toBe("hashMismatch");
        expect((await call("HEAD", `${files}/${sha256}`, patron.client.secret)).status).toBe(404);
    });

    it("refuses an upload without a link of its own", async () => {
        const patron = await newPatron();
        const files = `${origin}/pools/${patron.pool.id}/files`;
        const sha256 = await sha256Of(photo);
        const other = await sha256Of(new TextEncoder().encode("another file"));
        const asked = await expectJson<UploadResponse>(200, "POST", `/pools/${patron.pool.id}/files`, patron.client.secret, { sha256: other, size: 12 });
        const token = new URL(asked.upload!.parts[0]!.url).searchParams.get("token")!;
        expect((await upload({ method: "PUT", url: `${files}/${sha256}?token=${token}`, headers: {} }, photo)).status).toBe(401);
        expect((await upload({ method: "PUT", url: `${files}/${sha256}`, headers: { Authorization: `Bearer ${adminKey}` } }, photo)).status).toBe(401);
    });

    it("refuses an upload link to a pool that doesn't exist as it refuses an unknown link, and opens no board for that pool", async () => {
        const patron = await newPatron();
        const sha256 = await sha256Of(photo);
        const madeUp = "made-up";
        const toNoPool = await upload({ method: "PUT", url: `${origin}/pools/no-such-pool/files/${sha256}?token=${madeUp}`, headers: {} }, photo);
        const toRealPool = await upload({ method: "PUT", url: `${origin}/pools/${patron.pool.id}/files/${sha256}?token=${madeUp}`, headers: {} }, photo);
        expect(toNoPool.status).toBe(401);
        expect(await toNoPool.json()).toEqual(await toRealPool.json());
        const noPool = env.POOLS.idFromName("no-such-pool");
        expect((await listDurableObjectIds(env.POOLS)).some((id) => id.equals(noPool))).toBe(false);
    });

    it("refuses a path with a malformed escape as invalid", async () => {
        const refused = await call("GET", "/pools/%E0%A4%A/files", adminKey);
        expect(refused.status).toBe(400);
        expect(((await refused.json()) as ErrorResponse).error.code).toBe("invalid");
    });

    it("holds files per pool: another pool neither sees one nor reads it until it uploads the bytes itself", async () => {
        const first = await newPatron("the first patron");
        const second = await newPatron("the second patron");
        const sha256 = await uploadTo(first, photo);
        const theirs = `/pools/${second.pool.id}/files/${sha256}`;
        expect((await call("HEAD", theirs, second.client.secret)).status).toBe(404);
        expect((await call("GET", theirs, second.worker.secret)).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", `/pools/${second.pool.id}/jobs`, second.client.secret, { kind: "test.echo", files: [sha256] })).body.error.code).toBe("missingFiles");

        const asked = await expectJson<UploadResponse>(200, "POST", `/pools/${second.pool.id}/files`, second.client.secret, { sha256, size: photo.length });
        expect(asked.exists).toBe(false);
        expect((await upload(asked.upload!.parts[0]!, photo)).status).toBe(201);
        expect(new Uint8Array(await (await call("GET", theirs, second.worker.secret)).arrayBuffer())).toEqual(photo);
    });

    it("refuses an upload link used for another pool", async () => {
        const first = await newPatron("the first patron");
        const second = await newPatron("the second patron");
        const sha256 = await sha256Of(photo);
        const asked = await expectJson<UploadResponse>(200, "POST", `/pools/${first.pool.id}/files`, first.client.secret, { sha256, size: photo.length });
        const elsewhere = asked.upload!.parts[0]!.url.replace(first.pool.id, second.pool.id);
        expect((await upload({ ...asked.upload!.parts[0]!, url: elsewhere }, photo)).status).toBe(401);
        expect((await call("HEAD", `/pools/${second.pool.id}/files/${sha256}`, second.client.secret)).status).toBe(404);
    });

    it("refuses a job, or a result, that names files the pool doesn't hold", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const jobs = `/pools/${patron.pool.id}/jobs`;
        const missing = await sha256Of(new TextEncoder().encode("never uploaded"));
        const posted = await callJson<ErrorResponse>("POST", jobs, patron.client.secret, { kind: "test.echo", files: [missing] });
        expect(posted.status).toBe(400);
        expect(posted.body.error.code).toBe("missingFiles");
        expect(posted.body.error.message).toContain(missing);

        const job = await expectJson<Job>(201, "POST", jobs, patron.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await worker.ready();
        const reported = await callJson<ErrorResponse>("POST", `${jobs}/${job.id}/done`, patron.worker.secret, { attempt: 1, result: { output: null, files: [missing] }, record });
        expect([reported.status, reported.body.error.code]).toEqual([400, "missingFiles"]);
        worker.close();
    });
});

describe("big files", () => {
    /** Bytes that differ from part to part, so that parts put together in the wrong order would show. */
    function bigFile(size: number): Uint8Array {
        const bytes = new Uint8Array(size);
        for (let index = 0; index < size; index++) bytes[index] = (index * 31 + (index >> 20)) & 0xff;
        return bytes;
    }

    it("uploads a file bigger than one request in parts, in any order, and serves it whole", async () => {
        const patron = await newPatron();
        const bytes = bigFile(12 * 1024 * 1024 + 7);
        const sha256 = await sha256Of(bytes);
        const asked = await expectJson<UploadResponse>(200, "POST", `/pools/${patron.pool.id}/files`, patron.worker.secret, { sha256, size: bytes.length });
        const plan = asked.upload!;
        expect(plan.parts.length).toBeGreaterThan(1);
        expect(plan.parts.reduce((sum, part) => sum + part.length, 0)).toBe(bytes.length);

        const etags: { partNumber: number; etag: string }[] = [];
        for (const [index, part] of [...plan.parts.entries()].reverse()) {
            const response = await upload(part, bytes.subarray(part.offset, part.offset + part.length));
            expect(response.status).toBe(200);
            etags.push({ partNumber: index + 1, etag: response.headers.get("ETag")! });
        }
        expect((await call("HEAD", `/pools/${patron.pool.id}/files/${sha256}`, patron.client.secret)).status).toBe(404);
        const completed = await exports.default.fetch(new Request(plan.complete!.url, { method: "POST", headers: plan.complete!.headers, body: JSON.stringify({ parts: etags }) }));
        expect(completed.status, await completed.clone().text()).toBe(201);

        const download = await call("GET", `/pools/${patron.pool.id}/files/${sha256}`, patron.client.secret);
        expect(new Uint8Array(await download.arrayBuffer())).toEqual(bytes);
        const again = await exports.default.fetch(new Request(plan.complete!.url, { method: "POST", headers: plan.complete!.headers, body: JSON.stringify({ parts: etags }) }));
        expect(again.status).toBe(401);
    });

    it("refuses a part of the wrong length, and a complete before the parts", async () => {
        const patron = await newPatron();
        const bytes = bigFile(7 * 1024 * 1024);
        const sha256 = await sha256Of(bytes);
        const plan = (await expectJson<UploadResponse>(200, "POST", `/pools/${patron.pool.id}/files`, patron.client.secret, { sha256, size: bytes.length })).upload!;
        const first = plan.parts[0]!;
        const short = await upload(first, bytes.subarray(0, first.length - 1));
        expect([short.status, ((await short.json()) as ErrorResponse).error.code]).toEqual([400, "invalid"]);
        const early = await exports.default.fetch(new Request(plan.complete!.url, { method: "POST", headers: plan.complete!.headers, body: JSON.stringify({ parts: [] }) }));
        expect(early.status).toBe(400);
        expect((await call("HEAD", `/pools/${patron.pool.id}/files/${sha256}`, patron.client.secret)).status).toBe(404);
    });

    it("serves a range of a file, so that a broken download resumes", async () => {
        const patron = await newPatron();
        const sha256 = await uploadTo(patron, photo);
        const path = `/pools/${patron.pool.id}/files/${sha256}`;
        const rest = await call("GET", path, patron.worker.secret, undefined, { Range: "bytes=4-" });
        expect([rest.status, rest.headers.get("Content-Range")]).toEqual([206, `bytes 4-${photo.length - 1}/${photo.length}`]);
        expect(new Uint8Array(await rest.arrayBuffer())).toEqual(photo.subarray(4));
        const middle = await call("GET", path, patron.worker.secret, undefined, { Range: "bytes=2-5" });
        expect(new Uint8Array(await middle.arrayBuffer())).toEqual(photo.subarray(2, 6));
        expect((await call("GET", path, patron.worker.secret, undefined, { Range: `bytes=${photo.length}-` })).status).toBe(416);
    });

    it("serves the bytes itself, when asked for a redirect it can't sign", async () => {
        const patron = await newPatron();
        const sha256 = await uploadTo(patron, photo);
        const response = await call("GET", `/pools/${patron.pool.id}/files/${sha256}?redirect=1`, patron.worker.secret);
        expect(new Uint8Array(await response.arrayBuffer())).toEqual(photo);
    });
});
