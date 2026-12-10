// A job whose input files only its client has waits for that client, but not for ever: once the client has been away
// for the job's clientAwaySeconds, the queued job fails (DESIGN.md, "A quest's life"). The board's clock is moved by
// hand, and its alarm run by the test.

import type { Job, JobEvent } from "@taiverns/shared";
import { clientAwayDefaultSeconds } from "@taiverns/shared";
import { describe, expect, it, vi } from "vitest";
import { at, connectStore, expectJson, getJob, JobWatcher, newUser, postJob, runAlarm, sha256Of, TestWorker, uploadTo, useManualClock } from "./helpers";

const photo = await sha256Of("the bytes of an input image, which only the client has");

describe("a job whose client is away", () => {
    it("fails once its client went with the only copy of its files and stayed away its time, and says so to whoever follows it", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const clientAwaySeconds = 600;
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", files: [photo], clientAwaySeconds });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        await client.expect("state");
        const watcher = await JobWatcher.open(user.pool.id, user.client.secret, job.id);
        await watcher.expect("state");
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "noWorkers", position: 1 });

        clock.advance(30);
        client.close();
        await vi.waitFor(async () => expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "clientAway", position: 1, endsAt: at(clock, clientAwaySeconds) }));
        clock.advance(clientAwaySeconds - 1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("queued");

        clock.advance(1);
        expect(await runAlarm(user.pool.id)).toBe(true);
        const failed = await getJob(user.pool.id, user.client.secret, job.id);
        expect(failed).toMatchObject({ state: "failed", error: { code: "clientAway", message: expect.any(String), retryable: false }, waiting: null, endedAt: at(clock, 0), attempts: [] });
        expect(await watcher.expect("end")).toEqual({ type: "end", job: failed } satisfies JobEvent);
        watcher.close();
    });

    it("waits from its post for a client that never came to serve it", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", files: [photo] });
        expect([job.clientAwaySeconds, job.waiting]).toEqual([clientAwayDefaultSeconds, { reason: "clientAway", position: 1, endsAt: at(clock, clientAwayDefaultSeconds) }]);

        clock.advance(clientAwayDefaultSeconds);
        expect(await runAlarm(user.pool.id)).toBe(true);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).error?.code).toBe("clientAway");
    });

    it("stops the time while a client serves it again, and starts it anew when that client goes", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", files: [photo] });

        clock.advance(clientAwayDefaultSeconds - 1);
        const back = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        await back.expect("state");
        clock.advance(1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "noWorkers", position: 1 });

        clock.advance(10);
        back.close();
        await vi.waitFor(async () => expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting?.endsAt).toBe(at(clock, clientAwayDefaultSeconds)));
        clock.advance(clientAwayDefaultSeconds - 1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("queued");
        clock.advance(1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("failed");
    });

    it("fails as soon as it is back on the board when its client went while it ran and its time is up", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const clientAwaySeconds = 300;
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", files: [photo], clientAwaySeconds });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        client.close();
        await worker.expect("clientAway");

        clock.advance(clientAwaySeconds);
        // The peon kept the loot for its client until it gave up, and fails the attempt to be tried again.
        const requeued = await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${job.id}/failed`, user.worker.secret, { attempt: offer.attempt, error: { code: "clientAway", message: "Its client was away.", retryable: true } });
        expect(requeued.state).toBe("queued");
        expect(await runAlarm(user.pool.id)).toBe(true);
        const failed = await getJob(user.pool.id, user.client.secret, job.id);
        expect([failed.state, failed.error?.code, failed.error?.retryable, failed.attempts.map((attempt) => attempt.outcome)]).toEqual(["failed", "clientAway", false, ["failed"]]);
        worker.close();
    });

    it("leaves alone a job whose files the pool's store holds, or that has none", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        await connectStore(user);
        const held = await uploadTo(user, new TextEncoder().encode("an input image in the store"));
        const withHeld = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", files: [held] });
        const withNone = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, withHeld.id, true);
        await client.expect("state");
        client.close();
        await client.closed;

        clock.advance(clientAwayDefaultSeconds);
        await runAlarm(user.pool.id);
        for (const job of [withHeld, withNone]) expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "noWorkers", position: expect.any(Number) });
    });

    it("starts the time for a job left to its client when the pool's store goes", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        await connectStore(user);
        const held = await uploadTo(user, new TextEncoder().encode("an input image in the store, until it goes"));
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", files: [held] });
        expect(job.waiting?.reason).toBe("noWorkers");

        clock.advance(10);
        await expectJson(200, "DELETE", `/pools/${user.pool.id}/store`, user.key.secret);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "clientAway", position: 1, endsAt: at(clock, clientAwayDefaultSeconds) });
        clock.advance(clientAwayDefaultSeconds);
        expect(await runAlarm(user.pool.id)).toBe(true);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("failed");
    });
});
