// Files by sha256 in the pool's store: upload plans, the complete that makes the pool hold a file, files held per pool,
// and a pool with no store, which holds none.

import type { ErrorResponse, UploadResponse } from "@taiverns/shared";
import { listDurableObjectIds } from "cloudflare:test";
import { env, exports } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { adminKey, call, callJson, connectStore, expectJson, newUser, origin, sha256Of, uploadTo } from "./helpers";

/** Sends a POST to an upload's complete link, as a client would: with no key. */
function complete(url: string, body?: unknown): Promise<Response> {
    return exports.default.fetch(new Request(url, { method: "POST", headers: { "Content-Type": "application/json" }, body: body === undefined ? null : JSON.stringify(body) }));
}

const photo = new TextEncoder().encode("the bytes of an input image");

describe("files", () => {
    it("gives an upload plan for a file the pool lacks, and serves the file by hash once its bytes are in the store", async () => {
        const user = await newUser();
        const store = await connectStore(user);
        const files = `/pools/${user.pool.id}/files`;
        const sha256 = await sha256Of(photo);
        expect((await call("HEAD", `${files}/${sha256}`, user.client.secret)).status).toBe(404);

        const asked = await expectJson<UploadResponse>(200, "POST", files, user.client.secret, { sha256, size: photo.length });
        expect([asked.exists, new URL(asked.upload!.parts[0]!.url).origin]).toEqual([false, store.credentials.endpoint]);
        await uploadTo(user, photo);

        const head = await call("HEAD", `${files}/${sha256}`, user.worker.secret);
        expect([head.status, head.headers.get("Content-Length")]).toEqual([200, String(photo.length)]);
        expect(new Uint8Array(await (await call("GET", `${files}/${sha256}`, user.worker.secret)).arrayBuffer())).toEqual(photo);
        const redirect = await exports.default.fetch(new Request(`${origin}${files}/${sha256}?redirect=1`, { headers: { Authorization: `Bearer ${user.worker.secret}` }, redirect: "manual" }));
        expect([redirect.status, new URL(redirect.headers.get("Location")!).origin]).toEqual([302, store.credentials.endpoint]);
        expect(await expectJson<UploadResponse>(200, "POST", files, user.client.secret, { sha256, size: photo.length })).toEqual({ sha256, exists: true, upload: null });
    });

    it("holds a file only once its bytes are in the store, with its hash", async () => {
        const user = await newUser();
        await connectStore(user);
        const files = `/pools/${user.pool.id}/files`;
        const sha256 = await sha256Of(photo);
        const forged = new TextEncoder().encode("other bytes under that hash");
        const plan = (await expectJson<UploadResponse>(200, "POST", files, user.client.secret, { sha256, size: forged.length })).upload!;
        const early = await complete(plan.complete!.url);
        expect([early.status, ((await early.json()) as ErrorResponse).error.code]).toEqual([400, "missingFiles"]);
        const part = plan.parts[0]!;
        expect((await fetch(new Request(part.url, { method: part.method, headers: part.headers, body: forged }))).ok).toBe(false);
        expect((await complete(plan.complete!.url)).status).toBe(400);
        expect((await call("HEAD", `${files}/${sha256}`, user.client.secret)).status).toBe(404);
    });

    it("refuses a complete without a link of its own, or one for another pool", async () => {
        const first = await newUser("the first user");
        const second = await newUser("the second user");
        await connectStore(first);
        await connectStore(second);
        const sha256 = await sha256Of(photo);
        const other = await sha256Of("another file");
        const plan = (await expectJson<UploadResponse>(200, "POST", `/pools/${first.pool.id}/files`, first.client.secret, { sha256: other, size: 12 })).upload!;
        const link = new URL(plan.complete!.url);
        expect((await complete(link.toString().replace(other, sha256))).status).toBe(401);
        expect((await complete(`${origin}/pools/${first.pool.id}/files/${other}/complete`)).status).toBe(401);
        expect((await complete(link.toString().replace(first.pool.id, second.pool.id))).status).toBe(401);
    });

    it("refuses a complete to a pool that doesn't exist as it refuses an unknown link, and opens no board for that pool", async () => {
        const user = await newUser();
        const sha256 = await sha256Of(photo);
        const toNoPool = await complete(`${origin}/pools/no-such-pool/files/${sha256}/complete?token=made-up`);
        const toRealPool = await complete(`${origin}/pools/${user.pool.id}/files/${sha256}/complete?token=made-up`);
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
        const first = await newUser("the first user");
        const second = await newUser("the second user");
        await connectStore(first);
        await connectStore(second);
        const sha256 = await uploadTo(first, photo);
        const theirs = `/pools/${second.pool.id}/files/${sha256}`;
        expect((await call("HEAD", theirs, second.client.secret)).status).toBe(404);
        expect((await call("GET", theirs, second.worker.secret)).status).toBe(404);

        expect((await expectJson<UploadResponse>(200, "POST", `/pools/${second.pool.id}/files`, second.client.secret, { sha256, size: photo.length })).exists).toBe(false);
        await uploadTo(second, photo);
        expect(new Uint8Array(await (await call("GET", theirs, second.worker.secret)).arrayBuffer())).toEqual(photo);
    });

    it("serves a range of a file, so that a broken download resumes", async () => {
        const user = await newUser();
        await connectStore(user);
        const sha256 = await uploadTo(user, photo);
        const path = `/pools/${user.pool.id}/files/${sha256}`;
        const rest = await call("GET", path, user.worker.secret, undefined, { Range: "bytes=4-" });
        expect([rest.status, rest.headers.get("Content-Range")]).toEqual([206, `bytes 4-${photo.length - 1}/${photo.length}`]);
        expect(new Uint8Array(await rest.arrayBuffer())).toEqual(photo.subarray(4));
        const middle = await call("GET", path, user.worker.secret, undefined, { Range: "bytes=2-5" });
        expect(new Uint8Array(await middle.arrayBuffer())).toEqual(photo.subarray(2, 6));
        expect((await call("GET", path, user.worker.secret, undefined, { Range: `bytes=${photo.length}-` })).status).toBe(416);
    });

    it("holds no files in a pool with no store, and refuses to plan an upload to it", async () => {
        const user = await newUser();
        const sha256 = await sha256Of(photo);
        expect((await call("HEAD", `/pools/${user.pool.id}/files/${sha256}`, user.client.secret)).status).toBe(404);
        const refused = await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/files`, user.client.secret, { sha256, size: photo.length });
        expect([refused.status, refused.body.error.code]).toEqual([409, "noStore"]);
    });
});
