// Pools (tAIverns): who belongs to which, what a key can reach, and a peon serving several pools one job at a time.

import type { CreatedKey, ErrorResponse, Member, Pool, UploadResponse } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import { addMember, adminKey, call, callJson, done, expectJson, getJob, newKey, newPatron, newPool, poolObject, postJob, TestWorker, workerVersion } from "./helpers";

const sorted = (ids: string[]) => [...ids].sort();

describe("pools", () => {
    it("opens a pool private unless asked, with its owner as its first member", async () => {
        const patron = await newPatron();
        expect(patron.pool).toMatchObject({ name: "a pool", ownerAccountId: patron.account.id, public: false });
        expect((await expectJson<Member[]>(200, "GET", `/pools/${patron.pool.id}/members`, patron.client.secret)).map((member) => member.accountId)).toEqual([patron.account.id]);
        expect(await expectJson<Pool>(200, "GET", `/pools/${patron.pool.id}`, patron.worker.secret)).toEqual(patron.pool);
    });

    it("lets the owner add an account, whose keys then reach the pool, and remove it again", async () => {
        const owner = await newPatron("the owner");
        const fellow = await newPatron("a fellow patron");
        const pool = `/pools/${owner.pool.id}`;
        expect((await callJson<ErrorResponse>("GET", pool, fellow.key.secret)).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "x", pool: owner.pool.id })).status).toBe(404);

        expect(sorted((await addMember(owner, owner.pool.id, fellow)).map((member) => member.accountId))).toEqual(sorted([owner.account.id, fellow.account.id]));
        expect(await addMember(owner, owner.pool.id, fellow)).toHaveLength(2);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: owner.pool.id });
        const posted = await postJob(owner.pool.id, fellowClient.secret, { kind: "test.echo", input: "from a fellow" });
        expect([posted.pool, posted.accountId]).toEqual([owner.pool.id, fellow.account.id]);
        expect(sorted((await expectJson<Pool[]>(200, "GET", "/pools", fellow.key.secret)).map((listed) => listed.id))).toEqual(sorted([owner.pool.id, fellow.pool.id]));

        expect((await callJson<ErrorResponse>("POST", `${pool}/members`, fellow.key.secret, { accountId: fellow.account.id })).status).toBe(403);
        expect((await callJson<ErrorResponse>("DELETE", `${pool}/members/${owner.account.id}`, adminKey)).body.error.code).toBe("conflict");
        expect((await expectJson<Member[]>(200, "DELETE", `${pool}/members/${fellow.account.id}`, owner.key.secret)).map((member) => member.accountId)).toEqual([owner.account.id]);
        expect((await callJson<ErrorResponse>("GET", `${pool}/jobs/${posted.id}`, fellowClient.secret)).status).toBe(404);
    });

    it("lets anyone join a public pool, and nobody join a private one", async () => {
        const owner = await newPatron("the owner");
        const stranger = await newPatron("a stranger");
        const open = await newPool(owner.key.secret, "an open pool", true);
        expect(sorted((await expectJson<Pool[]>(200, "GET", "/pools", stranger.worker.secret)).map((pool) => pool.id))).toEqual(sorted([open.id, stranger.pool.id]));
        expect(await expectJson<Pool>(200, "GET", `/pools/${open.id}`, stranger.key.secret)).toEqual(open);
        expect((await callJson<ErrorResponse>("GET", `/pools/${open.id}/members`, stranger.key.secret)).status).toBe(404);

        expect(sorted((await expectJson<Member[]>(200, "POST", `/pools/${open.id}/join`, stranger.key.secret)).map((member) => member.accountId))).toEqual(sorted([owner.account.id, stranger.account.id]));
        const worker = await TestWorker.start(open.id, stranger.worker.secret);
        expect(await worker.ready()).toBeNull();
        worker.close();

        expect((await callJson<ErrorResponse>("POST", `/pools/${owner.pool.id}/join`, stranger.key.secret)).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", `/pools/${open.id}/join`, stranger.client.secret)).status).toBe(403);
        expect(sorted((await expectJson<Pool[]>(200, "GET", "/pools", adminKey)).map((pool) => pool.id))).toEqual(sorted([owner.pool.id, stranger.pool.id, open.id]));
    });

    it("keeps a key out of another pool's jobs, files and workers' connections", async () => {
        const owner = await newPatron("the owner");
        const stranger = await newPatron("a stranger");
        const pool = `/pools/${owner.pool.id}`;
        const job = await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" });
        const sha256 = "0".repeat(64);
        const calls: [string, string, string, unknown][] = [
            [stranger.client.secret, "POST", `${pool}/jobs`, { kind: "test.echo" }],
            [stranger.client.secret, "GET", `${pool}/jobs/${job.id}`, undefined],
            [stranger.client.secret, "POST", `${pool}/jobs/${job.id}/cancel`, undefined],
            [stranger.worker.secret, "POST", `${pool}/jobs/${job.id}/done`, { attempt: 1, result: { output: null, files: [] } }],
            [stranger.client.secret, "POST", `${pool}/files`, { sha256, size: 1 }],
            [stranger.client.secret, "HEAD", `${pool}/files/${sha256}`, undefined],
            [stranger.worker.secret, "GET", `${pool}/files/${sha256}`, undefined],
            [owner.client.secret, "GET", `/pools/no-such-pool/jobs/${job.id}`, undefined],
        ];
        for (const [key, method, path, body] of calls) expect([method, path, (await call(method, path, key, body)).status]).toEqual([method, path, 404]);
        for (const path of [`${pool}/workers/connect`, `${pool}/jobs/${job.id}/events`]) {
            const socket = await call("GET", path, path.endsWith("connect") ? stranger.worker.secret : stranger.client.secret, undefined, { Upgrade: "websocket" });
            expect([path, socket.status, socket.webSocket]).toEqual([path, 404, null]);
        }

        const second = await newPool(owner.key.secret, "the owner's second pool");
        const refused = await callJson<ErrorResponse>("POST", `/pools/${second.id}/jobs`, owner.client.secret, { kind: "test.echo" });
        expect([refused.status, refused.body.error]).toEqual([403, { code: "forbidden", message: "This client key posts to another pool." }]);
        expect((await callJson<UploadResponse>("POST", `/pools/${second.id}/files`, owner.client.secret, { sha256, size: 1 })).status).toBe(403);
    });

    it("offers a pool's jobs only to the workers serving it", async () => {
        const owner = await newPatron("the owner");
        const stranger = await newPatron("a stranger");
        const strangers = await TestWorker.start(stranger.pool.id, stranger.worker.secret);
        expect(await strangers.ready()).toBeNull();

        const posted = await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" });
        expect(posted.state).toBe("queued");
        const owners = await TestWorker.start(owner.pool.id, owner.worker.secret);
        expect((await owners.ready())!.id).toBe(posted.id);
        expect(strangers.unread).toEqual([]);
        strangers.close();
        owners.close();
    });

    it("lets a worker serving two pools take one job at a time: busy in one while it runs a job of the other", async () => {
        const patron = await newPatron();
        const second = await newPool(patron.key.secret, "a second pool");
        const secondClient = await newKey(patron.account.id, "client", "a quest giver for the second pool", second.id);
        const inFirst = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const inSecond = await TestWorker.start(second.id, patron.worker.secret);
        expect(await inFirst.ready()).toBeNull();
        expect(await inSecond.ready()).toBeNull();

        const first = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", input: "first" });
        const offer = (await inFirst.expect("offer")).job;
        expect(offer.id).toBe(first.id);
        await inSecond.busy();
        const waiting = await postJob(second.id, secondClient.secret, { kind: "test.echo", input: "waits" });
        expect(waiting.state).toBe("queued");
        expect(inSecond.unread).toEqual([]);

        await done(patron.pool.id, patron.worker.secret, offer);
        expect(await inFirst.ready()).toBeNull();
        const next = (await inSecond.ready())!;
        expect([next.id, next.attempt]).toEqual([waiting.id, 1]);
        inFirst.close();
        inSecond.close();
    });

    it("puts back, uncounted, an offer a worker declines because it took a job in another pool meanwhile", async () => {
        const patron = await newPatron();
        const second = await newPool(patron.key.secret, "a second pool");
        const secondClient = await newKey(patron.account.id, "client", "a quest giver for the second pool", second.id);
        const inFirst = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const inSecond = await TestWorker.start(second.id, patron.worker.secret);
        expect(await inFirst.ready()).toBeNull();
        expect(await inSecond.ready()).toBeNull();

        const taken = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const crossed = await postJob(second.id, secondClient.secret, { kind: "test.echo" });
        const offer = (await inFirst.expect("offer")).job;
        expect(offer.id).toBe(taken.id);
        const declined = (await inSecond.expect("offer")).job;
        expect([declined.id, declined.attempt]).toEqual([crossed.id, 1]);
        inSecond.send({ type: "decline", jobId: declined.id, attempt: declined.attempt });
        await inSecond.expect("declineAck");
        expect(await getJob(second.id, secondClient.secret, crossed.id)).toMatchObject({ state: "queued", worker: null, attempts: [] });

        const offers = await Promise.all([inFirst.heartbeat({ id: taken.id, attempt: 1 }), inSecond.heartbeat(null)]);
        expect(offers.map((ack) => ack.lease?.jobId ?? null)).toEqual([taken.id, null]);
        expect(inSecond.unread).toEqual([]);

        await done(patron.pool.id, patron.worker.secret, offer);
        const again = (await inSecond.ready())!;
        expect([again.id, again.attempt]).toEqual([crossed.id, 1]);
        inFirst.close();
        inSecond.close();
    });

    it("closes a worker's connection to a pool its account leaves, and to every pool when its key is revoked", async () => {
        const owner = await newPatron("the owner");
        const fellow = await newPatron("a fellow patron");
        await addMember(owner, owner.pool.id, fellow);
        const fellowInOwners = await TestWorker.start(owner.pool.id, fellow.worker.secret);
        const fellowInOwn = await TestWorker.start(fellow.pool.id, fellow.worker.secret);
        await expectJson<Member[]>(200, "DELETE", `/pools/${owner.pool.id}/members/${fellow.account.id}`, owner.key.secret);
        expect(await fellowInOwners.closed).toEqual({ code: 4001, reason: "The worker's account left the pool." });
        expect((await call("GET", `/pools/${owner.pool.id}/workers/connect`, fellow.worker.secret, undefined, { Upgrade: "websocket" })).status).toBe(404);

        const second = await newPool(fellow.key.secret, "the fellow's second pool");
        const fellowInSecond = await TestWorker.start(second.id, fellow.worker.secret);
        await expectJson(200, "DELETE", `/accounts/${fellow.account.id}/keys/${fellow.worker.id}`, fellow.key.secret);
        const revoked = { code: 4001, reason: "The worker's key was revoked." };
        expect(await Promise.all([fellowInOwn.closed, fellowInSecond.closed])).toEqual([revoked, revoked]);
    });

    it("keeps the version a worker registered with", async () => {
        const patron = await newPatron();
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const stored = await runInDurableObject(poolObject(patron.pool.id), (_, state) => state.storage.sql.exec("select id, version, plugins from workers").toArray());
        expect(stored).toEqual([{ id: patron.worker.id, version: workerVersion, plugins: JSON.stringify([{ name: "test", kinds: ["test.echo"] }]) }]);
        worker.close();
    });
});
