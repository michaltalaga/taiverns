// A worker key revoked with another of its account's to take its runs (CONTEXT.md, decision 83): what its worker ran, in
// every pool of the account, becomes the other's, its stats included, and the boards forget it.

import type { BoardView, CreatedKey, ErrorResponse, JobPage, Key, PoolStats } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { callJson, done, expectJson, getJob, joinPool, newKey, newPool, newUser, postJob, TestWorker, type User } from "./helpers";

const path = (user: User, keyId: string, runsTo: string) => `/accounts/${user.account.id}/keys/${keyId}?runsTo=${runsTo}`;

/** The key's worker runs as many quests in the pool as `count`, and goes. Returns their ids. */
async function runQuests(poolId: string, client: string, peon: CreatedKey, count: number): Promise<string[]> {
    const worker = await TestWorker.start(poolId, peon.secret);
    const ids: string[] = [];
    for (let i = 0; i < count; i++) {
        ids.push((await postJob(poolId, client, { kind: "test.echo" })).id);
        await done(poolId, peon.secret, (await worker.ready())!);
    }
    worker.close();
    return ids;
}

const ranBy = async (poolId: string, key: string, workerId: string) => (await expectJson<JobPage>(200, "GET", `/pools/${poolId}/jobs?worker=${workerId}`, key)).jobs.map((job) => job.id).sort();
const boardWorkers = async (poolId: string, key: string) => (await expectJson<BoardView>(200, "GET", `/pools/${poolId}/board`, key)).workers;

describe("a worker's runs, moved to another's as its key is revoked", () => {
    it("are the other's from then on, in each pool it ran them in, with their attempts and stats, and no one else's change", async () => {
        const user = await newUser();
        const { pool, key: { secret: key }, worker: old } = user;
        const [heir, bystander] = [await newKey(user.account.id, "worker", "the heir", pool.id), await newKey(user.account.id, "worker", "a bystander", pool.id)];
        const second = await newPool(key, "a pool the peon has left since");
        const secondClient = await newKey(user.account.id, "client", "its quest giver", second.id);
        await joinPool(user, second.id, old.id);
        const elsewhere = await runQuests(second.id, secondClient.secret, old, 1);
        await expectJson(200, "DELETE", `/pools/${second.id}/keys/${old.id}`, key);
        const olds = await runQuests(pool.id, user.client.secret, old, 2);
        const heirs = await runQuests(pool.id, user.client.secret, heir, 1);
        const others = await runQuests(pool.id, user.client.secret, bystander, 1);

        expect((await expectJson<Key>(200, "DELETE", path(user, old.id, heir.id), key)).revokedAt).not.toBeNull();

        expect(await ranBy(pool.id, key, old.id)).toEqual([]);
        expect(await ranBy(pool.id, key, heir.id)).toEqual([...olds, ...heirs].sort());
        expect(await ranBy(pool.id, key, bystander.id)).toEqual(others);
        expect(await ranBy(second.id, key, heir.id)).toEqual(elsewhere);
        expect((await getJob(pool.id, key, olds[0]!)).attempts.map((attempt) => attempt.worker)).toEqual([heir.id]);

        const { tallies } = await expectJson<PoolStats>(200, "GET", `/pools/${pool.id}/stats`, key);
        const attemptsOf = (workerId: string) => tallies.filter((tally) => tally.worker === workerId).reduce((sum, tally) => sum + tally.attempts, 0);
        expect([old, heir, bystander].map((peon) => attemptsOf(peon.id))).toEqual([0, 3, 1]);
        const workers = await boardWorkers(pool.id, key);
        expect(new Map(workers.map((worker) => [worker.id, worker.stats.succeeded]))).toEqual(new Map([[heir.id, 3], [bystander.id, 1]]));
        expect(await boardWorkers(second.id, key)).toEqual([]);
    });

    it("leave out the quest it held, which goes back on the board with that attempt undone", async () => {
        const user = await newUser();
        const heir = await newKey(user.account.id, "worker", "the heir", user.pool.id);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const held = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        expect((await worker.ready())!.id).toBe(held.id);

        await expectJson(200, "DELETE", path(user, user.worker.id, heir.id), user.key.secret);
        await worker.closed;
        const back = await getJob(user.pool.id, user.key.secret, held.id);
        expect([back.state, back.worker, back.attempts]).toEqual(["queued", null, []]);
        expect(await boardWorkers(user.pool.id, user.key.secret)).toEqual([]);
    });

    it("move for a key revoked before too, and moving them again changes nothing", async () => {
        const user = await newUser();
        const heir = await newKey(user.account.id, "worker", "the heir", user.pool.id);
        const ran = await runQuests(user.pool.id, user.client.secret, user.worker, 1);
        const revoked = await expectJson<Key>(200, "DELETE", `/accounts/${user.account.id}/keys/${user.worker.id}`, user.key.secret);
        expect(await ranBy(user.pool.id, user.key.secret, user.worker.id)).toEqual(ran);
        for (let i = 0; i < 2; i++) {
            expect(await expectJson<Key>(200, "DELETE", path(user, user.worker.id, heir.id), user.key.secret)).toEqual(revoked);
            expect(await ranBy(user.pool.id, user.key.secret, heir.id)).toEqual(ran);
        }
    });

    it("go only from a peon to another peon of its account's that isn't revoked; refused, the key still works", async () => {
        const user = await newUser();
        const stranger = await newUser("a stranger");
        const gone = await newKey(user.account.id, "worker", "a revoked peon", user.pool.id);
        await expectJson(200, "DELETE", `/accounts/${user.account.id}/keys/${gone.id}`, user.key.secret);
        const refused = async (from: string, to: string) => {
            const { status, body } = await callJson<ErrorResponse>("DELETE", path(user, from, to), user.key.secret);
            return [status, body.error.code];
        };
        for (const to of [user.worker, stranger.worker, user.client, gone]) expect([to.name, ...(await refused(user.worker.id, to.id))]).toEqual([to.name, 404, "notFound"]);
        expect(await refused(user.client.id, user.worker.id)).toEqual([400, "invalid"]);
        const keys = await expectJson<Key[]>(200, "GET", `/accounts/${user.account.id}/keys`, user.key.secret);
        expect(keys.filter((key) => key.revokedAt !== null).map((key) => key.id)).toEqual([gone.id]);
    });
});
