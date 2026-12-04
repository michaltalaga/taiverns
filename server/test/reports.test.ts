// Done, failed and cancel: what a worker reports, repeated until accepted, and what a quest giver can stop.

import type { ErrorResponse, Job } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { callJson, done, expectJson, getJob, newKey, newPatron, postJob, record, TestWorker, useManualClock } from "./helpers";

describe("reports and cancels", () => {
    it("accepts the same done again, and keeps the first result", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", input: "once" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = (await worker.ready())!;

        const first = await done(patron.pool.id, patron.worker.secret, offer, "first");
        const again = await done(patron.pool.id, patron.worker.secret, offer, "first");
        expect(again).toEqual(first);
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).result).toEqual({ output: "first", files: [] });
        worker.close();
    });

    it("accepts the same failed again", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await worker.ready();

        const report = { attempt: 1, error: { message: "The prompt is empty.", code: "emptyPrompt" }, record };
        const first = await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${posted.id}/failed`, patron.worker.secret, report);
        const again = await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${posted.id}/failed`, patron.worker.secret, report);
        expect(again).toEqual(first);
        expect(first.state).toBe("failed");
        expect(first.error).toEqual({ code: "emptyPrompt", message: "The prompt is empty.", retryable: false });
        expect(first.attempts[0]!.record).toEqual(record);
        worker.close();
    });

    it("tries a job again after a failure its plugin marked retryable, until maxAttempts", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", maxAttempts: 2 });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const retryable = { message: "The GPU ran out of memory.", code: "outOfMemory", retryable: true };

        await worker.ready();
        const requeued = await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${posted.id}/failed`, patron.worker.secret, { attempt: 1, error: retryable });
        expect(requeued.state).toBe("queued");

        expect((await worker.ready())!.attempt).toBe(2);
        const failed = await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${posted.id}/failed`, patron.worker.secret, { attempt: 2, error: retryable });
        expect(failed.state).toBe("failed");
        expect(failed.error).toEqual({ code: "outOfMemory", message: "The GPU ran out of memory.", retryable: true });
        expect(failed.attempts.map((attempt) => attempt.outcome)).toEqual(["failed", "failed"]);
        worker.close();
    });

    it("sends a cancel to the worker running the job", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = (await worker.ready())!;
        await worker.heartbeat({ id: offer.id, attempt: 1 });

        const cancelled = await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${posted.id}/cancel`, patron.client.secret);
        expect(cancelled.state).toBe("cancelled");
        expect(cancelled.attempts[0]!.outcome).toBe("cancelled");
        expect(await worker.expect("cancel")).toEqual({ type: "cancel", jobId: posted.id, attempt: 1, reason: "cancelled" });

        const late = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs/${posted.id}/done`, patron.worker.secret, { attempt: 1, result: { output: "too late", files: [] }, record });
        expect(late.status).toBe(409);
        expect(late.body.error.code).toBe("notLeased");
        expect(await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${posted.id}/cancel`, patron.client.secret)).toEqual(cancelled);
        worker.close();
    });

    it("cancels a queued job without a worker, and refuses to cancel a finished one", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const queued = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        expect((await expectJson<Job>(200, "POST", `/pools/${patron.pool.id}/jobs/${queued.id}/cancel`, patron.client.secret)).state).toBe("cancelled");

        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await done(patron.pool.id, patron.worker.secret, (await worker.ready())!);
        const refused = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs/${posted.id}/cancel`, patron.client.secret);
        expect(refused.status).toBe(409);
        expect(refused.body.error.code).toBe("conflict");
        worker.close();
    });

    it("refuses a report from a worker the attempt isn't leased to", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const other = await newKey(patron.account.id, "worker", "another peon");
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        await worker.ready();

        const refused = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs/${posted.id}/done`, other.secret, { attempt: 1, result: { output: null, files: [] }, record });
        expect(refused.status).toBe(409);
        expect(refused.body.error.code).toBe("notLeased");
        const wrongAttempt = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs/${posted.id}/done`, patron.worker.secret, { attempt: 2, result: { output: null, files: [] }, record });
        expect(wrongAttempt.status).toBe(409);
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).state).toBe("leased");
        worker.close();
    });
});
