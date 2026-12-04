// Leases, attempts and timeouts, with the board's clock moved by hand and its alarm run by the test.

import { describe, expect, it } from "vitest";
import { at, getJob, newPatron, postJob, runAlarm, TestWorker, useManualClock } from "./helpers";

describe("leases", () => {
    it("puts a job back on the board when its lease expires, with the attempt counted as lost", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", maxAttempts: 3 });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const leasedAt = at(clock, 0);
        expect((await worker.ready())!.attempt).toBe(1);

        clock.advance(59);
        expect(await runAlarm(patron.pool.id)).toBe(true);
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).state).toBe("leased");

        clock.advance(1);
        expect(await runAlarm(patron.pool.id)).toBe(true);
        expect(await worker.expect("cancel")).toEqual({ type: "cancel", jobId: posted.id, attempt: 1, reason: "lost" });
        const requeued = await getJob(patron.pool.id, patron.client.secret, posted.id);
        expect(requeued.state).toBe("queued");
        expect(requeued.worker).toBeNull();
        expect(requeued.attempts).toEqual([{ number: 1, worker: patron.worker.id, leasedAt, endedAt: at(clock, 0), outcome: "lost", error: { code: "lost", message: "The lease expired: the worker stopped sending heartbeats.", retryable: true }, record: null }]);

        expect((await worker.ready())!.attempt).toBe(2);
        worker.close();
    });

    it("renews the lease with each heartbeat", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await worker.ready();

        clock.advance(50);
        expect((await worker.heartbeat({ id: posted.id, attempt: 1 })).lease!.expiresAt).toBe(at(clock, 60));
        clock.advance(50);
        await runAlarm(patron.pool.id);
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).state).toBe("running");

        clock.advance(10);
        await runAlarm(patron.pool.id);
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).state).toBe("queued");
        worker.close();
    });

    it("fails the job when its last attempt is lost", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", maxAttempts: 1 });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await worker.ready();

        clock.advance(60);
        await runAlarm(patron.pool.id);
        const failed = await getJob(patron.pool.id, patron.client.secret, posted.id);
        expect(failed.state).toBe("failed");
        expect(failed.error).toEqual({ code: "lost", message: "The lease expired: the worker stopped sending heartbeats.", retryable: true });
        expect(failed.endedAt).toBe(at(clock, 0));
        expect(failed.attempts.map((attempt) => attempt.outcome)).toEqual(["lost"]);
        worker.close();
    });

    it("fails a job lost twice, whatever its maxAttempts, since it may be what crashes its workers", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", maxAttempts: 5 });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);

        await worker.ready();
        clock.advance(60);
        await runAlarm(patron.pool.id);
        await worker.expect("cancel");
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).state).toBe("queued");

        await worker.ready();
        clock.advance(60);
        await runAlarm(patron.pool.id);
        const failed = await getJob(patron.pool.id, patron.client.secret, posted.id);
        expect(failed.state).toBe("failed");
        expect(failed.error!.code).toBe("lostTwice");
        expect(failed.attempts.map((attempt) => attempt.outcome)).toEqual(["lost", "lost"]);
        worker.close();
    });

    it("counts a job as lost when its worker comes back saying it is free", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const first = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await first.ready();

        const restarted = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = await restarted.ready();
        expect(offer!.attempt).toBe(2);
        const job = await getJob(patron.pool.id, patron.client.secret, posted.id);
        expect(job.attempts.map((attempt) => [attempt.outcome, attempt.error?.message ?? null])).toEqual([["lost", "The worker said it was free while it held the job."], [null, null]]);
        restarted.close();
    });

    it("keeps the lease of a worker that reconnects mid-job and goes on", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const first = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await first.ready();
        first.close();

        clock.advance(30);
        const again = await TestWorker.start(patron.pool.id, patron.worker.secret);
        expect((await again.heartbeat({ id: posted.id, attempt: 1 })).lease!.expiresAt).toBe(at(clock, 60));
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).state).toBe("running");
        again.close();
    });

    it("cancels an attempt that runs past its timeout, and tries again", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", timeoutSeconds: 90 });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = await worker.ready();
        expect(offer!.deadlineAt).toBe(at(clock, 90));

        clock.advance(45);
        await worker.heartbeat({ id: posted.id, attempt: 1 });
        clock.advance(45);
        await runAlarm(patron.pool.id);
        expect(await worker.expect("cancel")).toEqual({ type: "cancel", jobId: posted.id, attempt: 1, reason: "timedOut" });
        const requeued = await getJob(patron.pool.id, patron.client.secret, posted.id);
        expect(requeued.state).toBe("queued");
        expect(requeued.attempts[0]!.outcome).toBe("timedOut");
        expect(requeued.attempts[0]!.error).toEqual({ code: "timedOut", message: "The attempt ran past the job's timeout of 90 seconds.", retryable: true });
        worker.close();
    });

    it("tells a worker that heartbeats for a job no longer its own to stop", async () => {
        const patron = await newPatron();
        const clock = await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await worker.ready();
        clock.advance(60);
        await runAlarm(patron.pool.id);
        expect((await worker.expect("cancel")).reason).toBe("lost");

        worker.send({ type: "heartbeat", job: { id: posted.id, attempt: 1, progress: null }, loadedModel: null, freeMemory: { ramGb: 20, vramGb: [7] } });
        expect(await worker.expect("cancel")).toEqual({ type: "cancel", jobId: posted.id, attempt: 1, reason: "lost" });
        expect((await worker.expect("heartbeatAck")).lease).toBeNull();
        worker.close();
    });

    it("leaves the alarm unset while no job is leased", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        expect(await runAlarm(patron.pool.id)).toBe(false);
    });
});
