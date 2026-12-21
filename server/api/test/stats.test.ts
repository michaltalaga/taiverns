// A pool's stats: its ended attempts, tallied as they end by the day, the job's kind, model version and quest giver, the
// worker that ran them and how each ended, with their todos and their time.

import type { ErrorResponse, PoolStats, StatsTally, Todo } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import type { PoolObject } from "../src/pool-object";
import { SqliteBoardStore } from "../src/sqlite-board-store";
import { addMember, addModel, adminKey, callJson, done, expectJson, type ManualClock, newKey, newUser, poolObject, postJob, runAlarm, TestWorker, useManualClock, type User } from "./helpers";

const daySeconds = 24 * 60 * 60;

const statsPath = (poolId: string, since: string | null) => `/pools/${poolId}/stats${since === null ? "" : `?since=${since}`}`;

const stats = async (poolId: string, key: string, since: string | null = null) => (await expectJson<PoolStats>(200, "GET", statsPath(poolId, since), key)).tallies;

/** The day the clock is on, as the stats write it. */
const today = (clock: ManualClock) => new Date(clock.now()).toISOString().slice(0, 10);

/** The tallies in an order of their own, since the stats promise none within a day. */
const sorted = (tallies: StatsTally[]) => [...tallies].sort((a, b) => JSON.stringify(a).localeCompare(JSON.stringify(b)));

const todos = (count: number): Todo[] => Array.from({ length: count }, () => ({ input: null, files: [] }));

/**
 * A pool's history over two days: on the first, two quests of three todos done in 10 and 20 seconds, and one with a model,
 * from another quest giver, that its plugin failed after 5 seconds; on the second, a quest lost once, when its lease ran
 * out after 61 seconds, then done in 30.
 */
async function twoDays(user: User): Promise<{ clock: ManualClock; days: string[]; expected: StatsTally[] }> {
    const clock = await useManualClock(user.pool.id);
    const model = await addModel(user.pool.id, user.key.secret, "my-image-model");
    const otherGiver = await newKey(user.account.id, "client", "another quest giver", user.pool.id);
    const worker = await TestWorker.start(user.pool.id, user.worker.secret);
    const first = today(clock);
    for (const seconds of [10, 20]) {
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: todos(3) });
        const offer = (await worker.ready())!;
        clock.advance(seconds);
        await done(user.pool.id, user.worker.secret, offer);
    }
    await postJob(user.pool.id, otherGiver.secret, { kind: "test.echo", model: model.name });
    const failing = (await worker.ready())!;
    clock.advance(5);
    await expectJson(200, "POST", `/pools/${user.pool.id}/jobs/${failing.id}/failed`, user.worker.secret, { attempt: failing.attempt, error: { message: "The prompt can't be read.", retryable: false } });

    clock.advance(daySeconds);
    const second = today(clock);
    const lost = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
    expect((await worker.ready())!.id).toBe(lost.id);
    clock.advance(61);
    await runAlarm(user.pool.id);
    expect((await worker.expect("cancel")).jobId).toBe(lost.id);
    const retried = (await worker.ready())!;
    clock.advance(30);
    await done(user.pool.id, user.worker.secret, retried);
    worker.close();

    const tally = (day: string, fields: Partial<StatsTally>): StatsTally => ({ day, kind: "test.echo", model: null, keyId: user.client.id, worker: user.worker.id, outcome: "succeeded", attempts: 1, todos: 1, ms: 0, ...fields });
    return {
        clock,
        days: [first, second],
        expected: [
            tally(first, { attempts: 2, todos: 6, ms: 30_000 }),
            tally(first, { model: { name: model.name, version: model.version }, keyId: otherGiver.id, outcome: "failed", ms: 5_000 }),
            tally(second, { outcome: "lost", ms: 61_000 }),
            tally(second, { ms: 30_000 }),
        ],
    };
}

describe("a pool's stats", () => {
    it("tally each ended attempt by its day, kind, model version, quest giver, peon and how it ended, with its todos and time", async () => {
        const user = await newUser();
        const { days, expected } = await twoDays(user);
        expect(sorted(await stats(user.pool.id, user.key.secret))).toEqual(sorted(expected));
        expect(sorted(await stats(user.pool.id, user.key.secret, days[1]!))).toEqual(sorted(expected.filter((tally) => tally.day === days[1])));
    });

    it("count no attempt before it ends, and keep counting those of a quest once it is deleted", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const offer = (await worker.ready())!;
        expect(await stats(user.pool.id, user.key.secret)).toEqual([]);
        clock.advance(7);
        await done(user.pool.id, user.worker.secret, offer);
        const counted = await stats(user.pool.id, user.key.secret);
        expect(counted.map((tally) => [tally.outcome, tally.attempts, tally.ms])).toEqual([["succeeded", 1, 7_000]]);
        await expectJson(200, "DELETE", `/pools/${user.pool.id}/jobs/${posted.id}`, user.key.secret);
        expect(await stats(user.pool.id, user.key.secret)).toEqual(counted);
        worker.close();
    });

    it("are read by the pool's members and admins alone", async () => {
        const owner = await newUser();
        const fellow = await newUser();
        const stranger = await newUser();
        await addMember(owner, owner.pool.id, fellow);
        const worker = await TestWorker.start(owner.pool.id, owner.worker.secret);
        await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" });
        await done(owner.pool.id, owner.worker.secret, (await worker.ready())!);
        worker.close();
        const shown = await stats(owner.pool.id, owner.key.secret);
        expect(shown).toHaveLength(1);
        expect(await stats(owner.pool.id, fellow.key.secret)).toEqual(shown);
        expect(await stats(owner.pool.id, adminKey)).toEqual(shown);
        for (const key of [owner.client.secret, owner.worker.secret]) expect((await callJson<ErrorResponse>("GET", statsPath(owner.pool.id, null), key)).body.error.code).toBe("forbidden");
        expect((await callJson<ErrorResponse>("GET", statsPath(owner.pool.id, null), stranger.key.secret)).status).toBe(404);
    });

    it("refuse a since that names no day", async () => {
        const user = await newUser();
        for (const since of ["yesterday", "2100-02-30", "2100-1-1"]) expect((await callJson<ErrorResponse>("GET", statsPath(user.pool.id, since), user.key.secret)).body.error.code).toBe("invalid");
    });

    it("count the attempts of a board made before it tallied them, and go on counting", async () => {
        const user = await newUser();
        const { clock, expected } = await twoDays(user);
        await runInDurableObject(poolObject(user.pool.id), (_: PoolObject, state: DurableObjectState) => {
            const sql = state.storage.sql;
            for (const { name } of sql.exec<{ name: string }>("select name from sqlite_master where type = 'trigger' and name like 'attempts_tallied_by_day%'").toArray()) sql.exec(`drop trigger ${name}`);
            sql.exec("drop table attempt_tallies");
            new SqliteBoardStore(sql);
        });
        expect(sorted(await stats(user.pool.id, user.key.secret))).toEqual(sorted(expected));

        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const offer = (await worker.ready())!;
        clock.advance(40);
        await done(user.pool.id, user.worker.secret, offer);
        worker.close();
        // It is done on the second day, as the quest done there before.
        const [doneBefore] = expected.slice(-1);
        expect(sorted(await stats(user.pool.id, user.key.secret))).toEqual(sorted(expected.map((tally) => (tally === doneBefore ? { ...tally, attempts: 2, todos: 2, ms: 70_000 } : tally))));
    });
});
