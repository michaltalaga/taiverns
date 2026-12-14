// A pool's store: the bucket its owner connects, checked before it is saved, never shown with its secret, and the one
// the pool's files then go to.

import type { BucketStore, ConnectStoreRequest, ErrorResponse, PoolStore, UploadResponse } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { FakeS3 } from "./fake-s3";
import { addMember, adminKey, callJson, expectJson, joinPool, newUser, sha256Of, useStoreFetch } from "./helpers";

function connection(fake: FakeS3): ConnectStoreRequest {
    const { endpoint, bucket, accessKeyId, secretAccessKey, region } = fake.credentials;
    return { endpoint, bucket, accessKeyId, secretAccessKey, region };
}

describe("a pool's store", () => {
    it("connects a bucket once it took an object and gave it back, and shows it without its secret", async () => {
        const owner = await newUser();
        const fake = new FakeS3();
        await useStoreFetch(owner.pool.id, fake.fetch);
        const store = `/pools/${owner.pool.id}/store`;
        const request = connection(fake);

        const connected = await expectJson<BucketStore>(201, "PUT", store, owner.key.secret, request);
        expect([connected.kind, connected.endpoint, connected.bucket, connected.accessKeyId, connected.region]).toEqual(["s3", request.endpoint, request.bucket, request.accessKeyId, request.region]);
        expect(fake.calls().map(([method]) => method)).toEqual(["PUT", "DELETE"]);
        expect(fake.objects.size).toBe(0);

        const shown = await expectJson<PoolStore>(200, "GET", store, owner.key.secret);
        expect(shown).toEqual(connected);
        for (const body of [connected, shown, await expectJson<PoolStore>(200, "PUT", store, adminKey, request), await expectJson<PoolStore>(200, "DELETE", store, owner.key.secret)]) {
            expect(JSON.stringify(body)).not.toContain(request.secretAccessKey);
        }
        expect((await callJson<ErrorResponse>("GET", store, owner.key.secret)).status).toBe(404);
        expect((await callJson<ErrorResponse>("DELETE", store, owner.key.secret)).status).toBe(404);
    });

    it("saves nothing when the bucket refuses, can't be reached, or isn't named right", async () => {
        const owner = await newUser();
        const fake = new FakeS3();
        await useStoreFetch(owner.pool.id, fake.fetch);
        const store = `/pools/${owner.pool.id}/store`;
        const refusals: [Partial<ConnectStoreRequest>, string][] = [
            [{ accessKeyId: "another-key" }, "storeUnreachable"],
            [{ bucket: "another-bucket" }, "storeUnreachable"],
            [{ endpoint: "https://another-store.test" }, "storeUnreachable"],
            [{ endpoint: `${fake.credentials.endpoint}/${fake.credentials.bucket}` }, "invalid"],
            [{ endpoint: "ftp://my-store.test" }, "invalid"],
            [{ bucket: "Not_A_Bucket" }, "invalid"],
        ];
        for (const [change, code] of refusals) {
            const refused = await callJson<ErrorResponse>("PUT", store, owner.key.secret, { ...connection(fake), ...change });
            expect([change, refused.body.error.code]).toEqual([change, code]);
            expect(JSON.stringify(refused.body)).not.toContain(fake.credentials.secretAccessKey);
        }
        expect((await callJson<ErrorResponse>("GET", store, owner.key.secret)).status).toBe(404);
    });

    it("is seen and changed only by the owner's own account key, or an admin", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a member");
        const stranger = await newUser("a stranger");
        await addMember(owner, owner.pool.id, fellow);
        await joinPool(fellow, owner.pool.id, fellow.worker.id);
        const fake = new FakeS3();
        await useStoreFetch(owner.pool.id, fake.fetch);
        const store = `/pools/${owner.pool.id}/store`;
        await expectJson<PoolStore>(201, "PUT", store, owner.key.secret, connection(fake));

        for (const key of [owner.client.secret, owner.worker.secret, fellow.key.secret, fellow.worker.secret]) {
            for (const [method, body] of [["GET", undefined], ["PUT", connection(fake)], ["DELETE", undefined]] as const) {
                expect([key, method, (await callJson<ErrorResponse>(method, store, key, body)).status]).toEqual([key, method, 403]);
            }
        }
        expect((await callJson<ErrorResponse>("GET", store, stranger.key.secret)).status).toBe(404);
        await expectJson<PoolStore>(200, "GET", store, adminKey);
    });

    it("is where the pool's files go once connected, and none go once disconnected", async () => {
        const owner = await newUser();
        const fake = new FakeS3();
        await useStoreFetch(owner.pool.id, fake.fetch);
        const store = `/pools/${owner.pool.id}/store`;
        const body = new TextEncoder().encode("a small file");
        const ask = async () => callJson<UploadResponse | ErrorResponse>("POST", `/pools/${owner.pool.id}/files`, owner.client.secret, { sha256: await sha256Of(body), size: body.length });

        const before = await ask();
        await expectJson<PoolStore>(201, "PUT", store, owner.key.secret, connection(fake));
        const connected = new URL((await expectJson<UploadResponse>(200, "POST", `/pools/${owner.pool.id}/files`, owner.client.secret, { sha256: await sha256Of(body), size: body.length })).upload!.parts[0]!.url);
        await expectJson<PoolStore>(200, "DELETE", store, owner.key.secret);
        const after = await ask();

        expect([connected.origin, connected.pathname.split("/")[1]]).toEqual([fake.credentials.endpoint, fake.credentials.bucket]);
        for (const refused of [before, after]) expect([refused.status, (refused.body as ErrorResponse).error.code]).toEqual([409, "noStore"]);
    });
});
