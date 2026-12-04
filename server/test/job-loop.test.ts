// A job's life through the server: posted, offered to a worker, followed by its quest giver, done.

import { describe, expect, it } from "vitest";
import { done, expectJson, getJob, JobWatcher, newPatron, postJob, record, TestWorker, useManualClock } from "./helpers";
import type { Job } from "@taiverns/shared";

describe("the job loop", () => {
    it("offers a posted job to a ready worker, renews its lease with heartbeats, and keeps the result and the record", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", input: { text: "hello" } });
        expect(posted.state).toBe("queued");
        expect(posted.attempts).toEqual([]);

        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = await worker.ready();
        expect(offer).toEqual({ id: posted.id, kind: "test.echo", input: { text: "hello" }, files: [], model: null, requirements: {}, attempt: 1, leaseExpiresAt: new Date(clock.time + 60_000).toISOString(), deadlineAt: null });
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).state).toBe("leased");

        clock.advance(10);
        const ack = await worker.heartbeat({ id: posted.id, attempt: 1, progress: { stage: "run", step: 1, steps: 3, message: "one of three", preview: null } });
        expect(ack.lease).toEqual({ jobId: posted.id, attempt: 1, expiresAt: new Date(clock.time + 60_000).toISOString() });
        const running = await getJob(patron.pool.id, patron.client.secret, posted.id);
        expect(running.state).toBe("running");
        expect(running.worker).toBe(patron.worker.id);
        expect(running.progress).toEqual({ stage: "run", step: 1, steps: 3, message: "one of three", preview: null });

        const finished = await done(patron.pool.id, patron.worker.secret, offer!, { text: "hello, back" });
        expect(finished.state).toBe("succeeded");
        expect(finished.result).toEqual({ output: { text: "hello, back" }, files: [] });
        expect(finished.attempts).toEqual([{ number: 1, worker: patron.worker.id, leasedAt: new Date(clock.time - 10_000).toISOString(), endedAt: new Date(clock.time).toISOString(), outcome: "succeeded", error: null, record }]);
        expect(await getJob(patron.pool.id, patron.client.secret, posted.id)).toEqual(finished);
        worker.close();
    });

    it("tells a worker that was waiting when a job comes", async () => {
        const patron = await newPatron();
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        expect(await worker.ready()).toBeNull();

        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", input: 7 });
        const offer = await worker.expect("offer");
        expect(offer.job.id).toBe(posted.id);
        expect(posted.state).toBe("leased");
        worker.close();
    });

    it("sends the quest giver the job's states and progress, then its end", async () => {
        const patron = await newPatron();
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", input: "watched" });
        const watcher = await JobWatcher.open(patron.pool.id, patron.client.secret, posted.id);
        expect((await watcher.expect("state")).job.state).toBe("queued");

        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = (await worker.ready())!;
        expect((await watcher.expect("state")).job.state).toBe("leased");

        await worker.heartbeat({ id: offer.id, attempt: 1, progress: { stage: "run", step: 2, steps: 3, message: null, preview: null } });
        expect((await watcher.expect("state")).job.state).toBe("running");
        expect(await watcher.expect("progress")).toEqual({ type: "progress", jobId: posted.id, attempt: 1, progress: { stage: "run", step: 2, steps: 3, message: null, preview: null } });

        await done(patron.pool.id, patron.worker.secret, offer, "watched, back");
        const end = await watcher.expect("end");
        expect(end.job.state).toBe("succeeded");
        expect(end.job.result).toEqual({ output: "watched, back", files: [] });
        worker.close();
    });

    it("sends only the end to a quest giver who comes after it", async () => {
        const patron = await newPatron();
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${posted.id}/cancel`, patron.client.secret);
        const watcher = await JobWatcher.open(patron.pool.id, patron.client.secret, posted.id);
        expect((await watcher.expect("end")).job.state).toBe("cancelled");
    });
});
