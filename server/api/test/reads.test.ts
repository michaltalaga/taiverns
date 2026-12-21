// What the board reads from its database for the work it does often: a lease's check, a heartbeat, a job offered, the
// dashboard's look at the board every few seconds. None of it may read the pool's whole history, since a pool's database
// is paid for by the rows read, and a pool keeps every job it ran and the files of the last month.

import type { BoardView, Job, JobOffer } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import type { PoolObject } from "../src/pool-object";
import { SqliteBoardStore } from "../src/sqlite-board-store";
import { connectStore, done, expectJson, getJob, type ManualClock, newUser, poolObject, postJob, runAlarm, sha256Of, TestWorker, useManualClock, type User } from "./helpers";

const day = 24 * 60 * 60;

const board = (user: User) => expectJson<BoardView>(200, "GET", `/pools/${user.pool.id}/board`, user.key.secret);

/** The rows the pool's board reads from its database while `work` runs. */
async function rowsRead(poolId: string, work: () => Promise<unknown>): Promise<number> {
    const cursors: { rowsRead: number }[] = [];
    await runInDurableObject(poolObject(poolId), (_: PoolObject, state: DurableObjectState) => {
        const sql = state.storage.sql;
        const exec = sql.exec.bind(sql);
        Object.assign(sql, {
            exec: (query: string, ...bindings: SqlStorageValue[]) => {
                const cursor = exec(query, ...bindings);
                cursors.push(cursor);
                return cursor;
            },
        });
    });
    try {
        await work();
    } finally {
        await runInDurableObject(poolObject(poolId), (_: PoolObject, state: DurableObjectState) => {
            delete (state.storage.sql as { exec?: unknown }).exec;
        });
    }
    return cursors.reduce((sum, cursor) => sum + cursor.rowsRead, 0);
}

/** Adds `count` jobs to the pool's history, each a copy of the ended one with files of its own, which its store holds. */
async function addHistory(poolId: string, ended: Job, count: number): Promise<void> {
    await runInDurableObject(poolObject(poolId), async (_: PoolObject, state: DurableObjectState) => {
        const store = new SqliteBoardStore(state.storage.sql);
        const { seq: _seq, deletedAt: _deletedAt, ...row } = (await store.getJob(ended.id))!;
        const [attempt] = await store.listAttempts(ended.id);
        for (let n = 0; n < count; n++) {
            const id = crypto.randomUUID();
            const [input, output] = await Promise.all([sha256Of(`${id} in`), sha256Of(`${id} out`)]);
            await store.insertJob({ ...row, id });
            await store.insertAttempt({ ...attempt!, jobId: id });
            for (const sha256 of [input, output]) await store.putFile({ sha256, size: 10, addedAt: row.endedAt! });
            await store.addJobFiles(id, [input], "input");
            await store.addJobFiles(id, [output], "output");
        }
    });
}

/**
 * A pool with a store and a history of `history` ended jobs, two days old, whose files are still kept, and a job running on
 * its worker now.
 */
async function busyPool(history: number): Promise<{ user: User; clock: ManualClock; worker: TestWorker; running: JobOffer }> {
    const user = await newUser();
    const clock = await useManualClock(user.pool.id);
    await connectStore(user);
    const worker = await TestWorker.start(user.pool.id, user.worker.secret);
    const first = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
    await done(user.pool.id, user.worker.secret, (await worker.ready())!);
    expect(await worker.ready()).toBeNull();
    await addHistory(user.pool.id, await getJob(user.pool.id, user.client.secret, first.id), history);
    clock.advance(2 * day);
    await runAlarm(user.pool.id);
    const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
    const running = (await worker.expect("offer")).job;
    expect(running.id).toBe(posted.id);
    await worker.heartbeat({ id: running.id, attempt: running.attempt });
    return { user, clock, worker, running };
}

/** The rows each frequent piece of work reads in a busy pool with `history` ended jobs. */
async function frequentReads(history: number): Promise<Record<string, number>> {
    const { user, clock, worker, running } = await busyPool(history);
    const reads: Record<string, number> = {};
    clock.advance(30);
    reads.alarm = await rowsRead(user.pool.id, () => runAlarm(user.pool.id));
    reads.heartbeat = await rowsRead(user.pool.id, () => worker.heartbeat({ id: running.id, attempt: running.attempt }));
    reads.board = await rowsRead(user.pool.id, () => board(user));
    // Not frequent, but the stats read their tallies, never the attempts they count.
    reads.stats = await rowsRead(user.pool.id, () => expectJson(200, "GET", `/pools/${user.pool.id}/stats`, user.key.secret));
    reads.posted = await rowsRead(user.pool.id, () => postJob(user.pool.id, user.client.secret, { kind: "test.echo" }));
    reads.done = await rowsRead(user.pool.id, () => done(user.pool.id, user.worker.secret, running));
    reads.offered = await rowsRead(user.pool.id, () => worker.ready());
    worker.close();
    return reads;
}

describe("what the board reads for its frequent work", () => {
    it("is as much for a pool with a long history as for one with a short one", async () => {
        const short = await frequentReads(30);
        const long = await frequentReads(300);
        expect(long).toEqual(short);
    });
});

describe("the board's tallies", () => {
    it("count the jobs and attempts of a board made before it kept them, and go on counting", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const lost = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const cancelled = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const first = (await worker.ready())!;
        clock.advance(10);
        await done(user.pool.id, user.worker.secret, first);
        // The second is offered, and lost when its lease runs out; then deleted, once cancelled, the third counts in no state.
        const second = (await worker.ready())!;
        expect(second.id).toBe(lost.id);
        clock.advance(61);
        await runAlarm(user.pool.id);
        expect((await worker.expect("cancel")).jobId).toBe(lost.id);
        await expectJson(200, "POST", `/pools/${user.pool.id}/jobs/${cancelled.id}/cancel`, user.client.secret);
        await expectJson(200, "DELETE", `/pools/${user.pool.id}/jobs/${cancelled.id}`, user.key.secret);
        const before = await board(user);
        expect(before.counts).toMatchObject({ queued: 1, succeeded: 1, cancelled: 0 });
        expect(before.workers[0]?.stats).toEqual({ succeeded: 1, failed: 0, lost: 1, averageMs: 10_000 });

        await runInDurableObject(poolObject(user.pool.id), (_: PoolObject, state: DurableObjectState) => {
            const sql = state.storage.sql;
            for (const { name } of sql.exec<{ name: string }>("select name from sqlite_master where type = 'trigger'").toArray()) sql.exec(`drop trigger ${name}`);
            sql.exec("drop table job_counts");
            sql.exec("drop table worker_tallies");
            new SqliteBoardStore(sql);
        });
        const after = await board(user);
        expect([after.counts, after.workers[0]?.stats]).toEqual([before.counts, before.workers[0]?.stats]);

        const retried = (await worker.ready())!;
        expect([retried.id, retried.attempt]).toEqual([lost.id, 2]);
        clock.advance(20);
        await done(user.pool.id, user.worker.secret, retried);
        const later = await board(user);
        expect(later.counts).toMatchObject({ queued: 0, succeeded: 2 });
        expect(later.workers[0]?.stats).toEqual({ succeeded: 2, failed: 0, lost: 1, averageMs: 15_000 });
    });
});
