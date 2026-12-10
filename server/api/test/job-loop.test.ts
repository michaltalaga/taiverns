// A job's life through the server: posted, offered to a worker, followed by its quest giver, done.

import { describe, expect, it } from "vitest";
import { document, done, expectJson, getJob, handedOver, JobWatcher, newUser, postJob, progressOf, record, TestWorker, useEndedGrace, useManualClock } from "./helpers";
import type { Job } from "@taiverns/shared";

describe("the job loop", () => {
    it("offers a posted job to a ready worker, renews its lease with heartbeats, and keeps the result and the record", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const todos = [{ input: await document({ text: "hello" }), files: [] }];
        const progress = progressOf({ stage: "run", step: 1, steps: 3, message: "one of three", todo: 1, todos: 1 });
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos });
        expect([posted.state, posted.todos, posted.attempts]).toEqual(["queued", todos, []]);
        // Only the client has the input document: it serves it.
        const client = await JobWatcher.open(user.pool.id, user.client.secret, posted.id, true);

        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = await worker.ready();
        expect(offer).toEqual({ id: posted.id, kind: "test.echo", todos, model: null, requirements: {}, attempt: 1, leaseExpiresAt: new Date(clock.time + 60_000).toISOString(), deadlineAt: null });
        expect((await getJob(user.pool.id, user.client.secret, posted.id)).state).toBe("leased");

        clock.advance(10);
        const ack = await worker.heartbeat({ id: posted.id, attempt: 1, progress });
        expect(ack.lease).toEqual({ jobId: posted.id, attempt: 1, expiresAt: new Date(clock.time + 60_000).toISOString() });
        const running = await getJob(user.pool.id, user.client.secret, posted.id);
        expect(running.state).toBe("running");
        expect(running.worker).toBe(user.worker.id);
        expect(running.progress).toEqual(progress);

        const results = [{ output: await document({ text: "hello, back" }), files: [], error: null }];
        const finished = await done(user.pool.id, user.worker.secret, offer!, results, handedOver);
        expect(finished.state).toBe("succeeded");
        expect(finished.result).toEqual({ todos: results });
        expect(finished.attempts).toEqual([{ number: 1, worker: user.worker.id, leasedAt: new Date(clock.time - 10_000).toISOString(), endedAt: new Date(clock.time).toISOString(), outcome: "succeeded", error: null, record: { ...record, transfer: handedOver } }]);
        expect(await getJob(user.pool.id, user.client.secret, posted.id)).toEqual(finished);
        worker.close();
        client.close();
    });

    it("tells a worker that was waiting when a job comes", async () => {
        const user = await newUser();
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await worker.ready()).toBeNull();

        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const offer = await worker.expect("offer");
        expect(offer.job.id).toBe(posted.id);
        expect(posted.state).toBe("leased");
        worker.close();
    });

    it("sends the quest giver the job's states and progress, then its end", async () => {
        const user = await newUser();
        const progress = progressOf({ stage: "run", step: 2, steps: 3 });
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const watcher = await JobWatcher.open(user.pool.id, user.client.secret, posted.id);
        expect((await watcher.expect("state")).job.state).toBe("queued");

        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        expect((await watcher.expect("state")).job.state).toBe("leased");

        await worker.heartbeat({ id: offer.id, attempt: 1, progress });
        expect((await watcher.expect("state")).job.state).toBe("running");
        expect(await watcher.expect("progress")).toEqual({ type: "progress", jobId: posted.id, attempt: 1, progress });

        await done(user.pool.id, user.worker.secret, offer);
        const end = await watcher.expect("end");
        expect(end.job.state).toBe("succeeded");
        expect(end.job.result).toEqual({ todos: [{ output: null, files: [], error: null }] });
        // Having read the end, the quest giver closes the connection: the server leaves that to it.
        expect(await closedWithin(watcher, 200)).toBe(false);
        watcher.close();
        await watcher.closed;
        worker.close();
    });

    it("sends only the end to a quest giver who comes after it", async () => {
        const user = await newUser();
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${posted.id}/cancel`, user.client.secret);
        const watcher = await JobWatcher.open(user.pool.id, user.client.secret, posted.id);
        expect((await watcher.expect("end")).job.state).toBe("cancelled");
        expect(await closedWithin(watcher, 200)).toBe(false);
        watcher.close();
        await watcher.closed;
    });

    it("closes the connections that quest givers leave open after the end, once they have had time to close them", async () => {
        const user = await newUser();
        await useEndedGrace(user.pool.id, 100);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const following = await JobWatcher.open(user.pool.id, user.client.secret, posted.id);
        await following.expect("state");
        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${posted.id}/cancel`, user.client.secret);
        await following.expect("end");
        const after = await JobWatcher.open(user.pool.id, user.client.secret, posted.id);
        await after.expect("end");

        expect((await following.closed).code).toBe(1000);
        expect((await after.closed).code).toBe(1000);
    });
});

/** Whether the server closes the watcher's connection within `ms`. */
function closedWithin(watcher: JobWatcher, ms: number): Promise<boolean> {
    return Promise.race([watcher.closed.then(() => true), new Promise<boolean>((resolve) => setTimeout(() => resolve(false), ms))]);
}
