// Which pools a worker key serves: those it has joined, one at a time, among its account's (CONTEXT.md, decision 60). Its
// worker learns them from `GET /me`, and hears over its connections when they change; leaving a pool gives back the job
// it held there at once.

import { closeCodes, type ErrorResponse, type Key, type Me } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import type { DirectoryObject } from "../src/directory-object";
import { SqliteDirectoryStore } from "../src/sqlite-directory-store";
import { addMember, adminKey, call, callJson, expectJson, getJob, joinPool, newKey, newPool, newUser, postJob, TestWorker, type User } from "./helpers";

const sorted = (ids: readonly string[]) => [...ids].sort();

async function servedPools(key: string): Promise<string[]> {
    return sorted((await expectJson<Me>(200, "GET", "/me", key)).pools);
}

async function connectStatus(poolId: string, key: string): Promise<number> {
    return (await call("GET", `/pools/${poolId}/workers/connect`, key, undefined, { Upgrade: "websocket" })).status;
}

/** A user with a second pool, a quest giver for it, and their worker key, which has joined only the first. */
async function withSecondPool(): Promise<{ user: User; second: string; secondClient: string }> {
    const user = await newUser();
    const second = (await newPool(user.key.secret, "a second pool")).id;
    const secondClient = (await newKey(user.account.id, "client", "a quest giver for the second pool", second)).secret;
    return { user, second, secondClient };
}

describe("a worker key's pools", () => {
    it("are those it joined, which its connections hear of when it joins another, and which it then serves", async () => {
        const { user, second, secondClient } = await withSecondPool();
        const inFirst = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await inFirst.ready()).toBeNull();
        expect(await servedPools(user.worker.secret)).toEqual([user.pool.id]);
        expect(await connectStatus(second, user.worker.secret)).toBe(404);

        expect((await joinPool(user, second, user.worker.id)).pools).toEqual([second]);
        expect(sorted((await inFirst.expect("pools")).pools)).toEqual(sorted([user.pool.id, second]));
        expect(await servedPools(user.worker.secret)).toEqual(sorted([user.pool.id, second]));
        const inSecond = await TestWorker.start(second, user.worker.secret);
        expect(await inSecond.ready()).toBeNull();
        const job = await postJob(second, secondClient, { kind: "test.echo" });
        expect((await inSecond.expect("offer")).job.id).toBe(job.id);

        const own = await expectJson<Key[]>(200, "GET", `/accounts/${user.account.id}/keys`, user.key.secret);
        expect(sorted(own.find((key) => key.id === user.worker.id)!.pools!)).toEqual(sorted([user.pool.id, second]));
        // A pool's list of keys says whether each worker key joined that pool, and nothing of others.
        const inPool = await expectJson<Key[]>(200, "GET", `/pools/${second}/keys`, user.key.secret);
        expect(inPool.find((key) => key.id === user.worker.id)!.pools).toEqual([second]);
        inFirst.close();
        inSecond.close();
    });

    it("are joined by their own user only, among the pools their account belongs to, and left by their user or the pool's owner", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        const stranger = await newUser("a stranger");
        const join = (key: string, poolId: string, keyId: string) => callJson<ErrorResponse>("PUT", `/pools/${poolId}/keys/${keyId}`, key);
        const leave = (key: string, poolId: string, keyId: string) => callJson<ErrorResponse>("DELETE", `/pools/${poolId}/keys/${keyId}`, key);
        const refused = async (response: Promise<{ status: number; body: ErrorResponse }>) => {
            const { status, body } = await response;
            return [status, body.error.code];
        };

        // Not yet a member of the owner's pool; then a member, whose peon the owner can't add for them.
        expect(await refused(join(fellow.key.secret, owner.pool.id, fellow.worker.id))).toEqual([404, "notFound"]);
        await addMember(owner, owner.pool.id, fellow);
        expect(await refused(join(owner.key.secret, owner.pool.id, fellow.worker.id))).toEqual([404, "notFound"]);
        expect(await refused(join(fellow.worker.secret, owner.pool.id, fellow.worker.id))).toEqual([403, "forbidden"]);
        expect(await refused(join(fellow.key.secret, owner.pool.id, fellow.client.id))).toEqual([400, "invalid"]);
        expect((await joinPool(fellow, owner.pool.id, fellow.worker.id)).pools).toEqual([owner.pool.id]);
        expect(await servedPools(fellow.worker.secret)).toEqual(sorted([fellow.pool.id, owner.pool.id]));

        expect(await refused(leave(stranger.key.secret, owner.pool.id, fellow.worker.id))).toEqual([404, "notFound"]);
        expect(await refused(leave(owner.key.secret, fellow.pool.id, fellow.worker.id))).toEqual([404, "notFound"]);
        expect(await refused(leave(owner.key.secret, owner.pool.id, owner.client.id))).toEqual([400, "invalid"]);
        expect((await expectJson<Key>(200, "DELETE", `/pools/${owner.pool.id}/keys/${fellow.worker.id}`, owner.key.secret)).pools).toEqual([]);
        expect(await servedPools(fellow.worker.secret)).toEqual([fellow.pool.id]);
        // Leaving again changes nothing; the fellow can leave their own pool too, and serve none.
        expect((await expectJson<Key>(200, "DELETE", `/pools/${fellow.pool.id}/keys/${fellow.worker.id}`, fellow.key.secret)).pools).toEqual([]);
        expect(await servedPools(fellow.worker.secret)).toEqual([]);
        expect(await connectStatus(fellow.pool.id, fellow.worker.secret)).toBe(404);
        await expectJson<Key>(200, "PUT", `/pools/${fellow.pool.id}/keys/${fellow.worker.id}`, adminKey);
        expect(await servedPools(fellow.worker.secret)).toEqual([fellow.pool.id]);
    });

    it("are left by every key of an account that leaves a pool", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        await addMember(owner, owner.pool.id, fellow);
        await joinPool(fellow, owner.pool.id, fellow.worker.id);
        await expectJson(200, "DELETE", `/pools/${owner.pool.id}/members/${fellow.account.id}`, owner.key.secret);
        // Coming back as a member brings none of its peons back: its user adds them again.
        await addMember(owner, owner.pool.id, fellow);
        expect(await servedPools(fellow.worker.secret)).toEqual([fellow.pool.id]);
    });

    it("are picked when the key is made, among the account's pools, and none unless some are", async () => {
        const { user, second } = await withSecondPool();
        const both = await expectJson<Key>(201, "POST", `/accounts/${user.account.id}/keys`, user.key.secret, { role: "worker", name: "a peon for both", pools: [user.pool.id, second] });
        expect(sorted(both.pools!)).toEqual(sorted([user.pool.id, second]));
        const none = await expectJson<Key & { secret: string }>(201, "POST", `/accounts/${user.account.id}/keys`, user.key.secret, { role: "worker", name: "a peon for later" });
        expect(none.pools).toEqual([]);
        expect(await servedPools(none.secret)).toEqual([]);
    });

    it("were every pool of its account, for a key made before keys had pools of their own", async () => {
        const { user, second } = await withSecondPool();
        const fellow = await newUser("a fellow user");
        await addMember(fellow, fellow.pool.id, user);
        await runInDurableObject(env.DIRECTORY.get(env.DIRECTORY.idFromName("directory")), (_: DirectoryObject, state: DurableObjectState) => {
            state.storage.sql.exec("drop table worker_pools");
            new SqliteDirectoryStore(state.storage.sql);
        });
        expect(await servedPools(user.worker.secret)).toEqual(sorted([user.pool.id, second, fellow.pool.id]));
        expect(await servedPools(fellow.worker.secret)).toEqual([fellow.pool.id]);
    });
});

describe("a worker that leaves a pool", () => {
    it("gives back the job it held there at once, its attempt undone, and is told to stop it", async () => {
        const { user, second, secondClient } = await withSecondPool();
        await joinPool(user, second, user.worker.id);
        const inFirst = await TestWorker.start(user.pool.id, user.worker.secret);
        const inSecond = await TestWorker.start(second, user.worker.secret);
        expect(await inFirst.ready()).toBeNull();
        expect(await inSecond.ready()).toBeNull();
        const job = await postJob(second, secondClient, { kind: "test.echo" });
        const offer = (await inSecond.expect("offer")).job;
        await inSecond.heartbeat({ id: offer.id, attempt: offer.attempt });

        await expectJson(200, "DELETE", `/pools/${second}/keys/${user.worker.id}`, user.key.secret);
        expect((await inSecond.expect("pools")).pools).toEqual([user.pool.id]);
        expect(await inSecond.expect("cancel")).toEqual({ type: "cancel", jobId: job.id, attempt: 1, reason: "left" });
        await inSecond.closed;
        expect((await inFirst.expect("pools")).pools).toEqual([user.pool.id]);
        const back = await getJob(second, secondClient, job.id);
        expect([back.state, back.worker, back.attempts]).toEqual(["queued", null, []]);
        expect(await connectStatus(second, user.worker.secret)).toBe(404);

        // Another worker takes it as its first attempt.
        const other = await newKey(user.account.id, "worker", "another peon", second);
        const taker = await TestWorker.start(second, other.secret);
        expect((await taker.ready())?.attempt).toBe(1);
        inFirst.close();
        taker.close();
    });

    it("gives back its job the same way when its key is revoked", async () => {
        const user = await newUser();
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await worker.ready()).toBeNull();
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const offer = (await worker.expect("offer")).job;

        await expectJson(200, "DELETE", `/accounts/${user.account.id}/keys/${user.worker.id}`, user.key.secret);
        expect(await worker.expect("cancel")).toEqual({ type: "cancel", jobId: job.id, attempt: offer.attempt, reason: "left" });
        expect((await worker.closed).code).toBe(closeCodes.removed);
        const back = await getJob(user.pool.id, user.client.secret, job.id);
        expect([back.state, back.attempts]).toEqual(["queued", []]);
    });
});

// A key runs one peon: another connection with it takes the place of the one open, which is closed so that its peon ends
// rather than connect again (CONTEXT.md, decision 65).
describe("a worker key connected to a pool a second time", () => {
    it("closes the first connection, replaced, and offers the pool's jobs to the second", async () => {
        const user = await newUser();
        const first = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await first.ready()).toBeNull();

        const second = await TestWorker.start(user.pool.id, user.worker.secret);
        expect((await first.closed).code).toBe(closeCodes.replaced);
        expect(await second.ready()).toBeNull();
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        expect((await second.expect("offer")).job.id).toBe(job.id);
        second.close();
    });
});
