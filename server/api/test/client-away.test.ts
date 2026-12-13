// A job whose input files only its client has waits for that client, but not for ever: once the client has been away
// for the job's time, its own or else its pool's, the queued job is cancelled, and its error says why (DESIGN.md, "A
// quest's life"). The board's clock is moved by hand, and its alarm run by the test.

import type { ErrorResponse, Job, JobEvent, PoolSettings } from "@taiverns/shared";
import { clientAwayDefaultSeconds, clientAwayMaxSeconds, clientAwayMinSeconds } from "@taiverns/shared";
import { describe, expect, it, vi } from "vitest";
import { addMember, adminKey, at, callJson, connectStore, expectJson, getJob, JobWatcher, newUser, postJob, runAlarm, sha256Of, TestWorker, uploadTo, useManualClock } from "./helpers";

const photo = await sha256Of("the bytes of an input image, which only the client has");

describe("a job whose client is away", () => {
    it("is cancelled once its client went with the only copy of its files and stayed away its time, and says why to whoever follows it", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const clientAwaySeconds = 600;
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }], clientAwaySeconds });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        await client.expect("state");
        const watcher = await JobWatcher.open(user.pool.id, user.client.secret, job.id);
        await watcher.expect("state");
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "noWorkers", position: 1 });

        clock.advance(30);
        client.close();
        await vi.waitFor(async () => expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "clientAway", position: 1, until: at(clock, clientAwaySeconds) }));
        clock.advance(clientAwaySeconds - 1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("queued");

        clock.advance(1);
        expect(await runAlarm(user.pool.id)).toBe(true);
        const cancelled = await getJob(user.pool.id, user.client.secret, job.id);
        expect(cancelled).toMatchObject({ state: "cancelled", error: { code: "clientAway", message: expect.any(String), retryable: false }, waiting: null, endedAt: at(clock, 0), attempts: [] });
        expect(await watcher.expect("end")).toEqual({ type: "end", job: cancelled } satisfies JobEvent);
        watcher.close();
    });

    it("waits from its post for a client that never came to serve it", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        expect([job.clientAwaySeconds, job.waiting]).toEqual([null, { reason: "clientAway", position: 1, until: at(clock, clientAwayDefaultSeconds) }]);

        clock.advance(clientAwayDefaultSeconds);
        expect(await runAlarm(user.pool.id)).toBe(true);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).error?.code).toBe("clientAway");
    });

    it("stops the time while a client serves it again, and starts it anew when that client goes", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });

        clock.advance(clientAwayDefaultSeconds - 1);
        const back = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        await back.expect("state");
        clock.advance(1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "noWorkers", position: 1 });

        clock.advance(10);
        back.close();
        await vi.waitFor(async () => expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting?.until).toBe(at(clock, clientAwayDefaultSeconds)));
        clock.advance(clientAwayDefaultSeconds - 1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("queued");
        clock.advance(1);
        await runAlarm(user.pool.id);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("cancelled");
    });

    it("is cancelled as soon as it is back on the board when its client went while it ran and its time is up", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const clientAwaySeconds = 300;
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }], clientAwaySeconds });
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
        const cancelled = await getJob(user.pool.id, user.client.secret, job.id);
        expect([cancelled.state, cancelled.error?.code, cancelled.attempts.map((attempt) => attempt.outcome)]).toEqual(["cancelled", "clientAway", ["failed"]]);
        worker.close();
    });

    it("leaves alone a job whose files the pool's store holds, or that has none", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        await connectStore(user);
        const held = await uploadTo(user, new TextEncoder().encode("an input image in the store"));
        const withHeld = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [held] }] });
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
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [held] }] });
        expect(job.waiting?.reason).toBe("noWorkers");

        clock.advance(10);
        await expectJson(200, "DELETE", `/pools/${user.pool.id}/store`, user.key.secret);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting).toEqual({ reason: "clientAway", position: 1, until: at(clock, clientAwayDefaultSeconds) });
        clock.advance(clientAwayDefaultSeconds);
        expect(await runAlarm(user.pool.id)).toBe(true);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).state).toBe("cancelled");
    });
});

describe("a pool's time for a client away", () => {
    it("is taken by a job that sets none, while one that does keeps its own, and goes back to the server's default", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const settings = `/pools/${user.pool.id}/settings`;
        expect(await expectJson<PoolSettings>(200, "GET", settings, user.key.secret)).toEqual({ clientAwaySeconds: null, keepInputsSeconds: null, keepOutputsSeconds: null, keepModelFilesSeconds: null } satisfies PoolSettings);
        const poolSeconds = 300;
        expect(await expectJson<PoolSettings>(200, "PATCH", settings, user.key.secret, { clientAwaySeconds: poolSeconds })).toMatchObject({ clientAwaySeconds: poolSeconds });
        expect(await expectJson<PoolSettings>(200, "PATCH", settings, user.key.secret, {})).toMatchObject({ clientAwaySeconds: poolSeconds });

        const taking = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        const ownSeconds = 900;
        const keeping = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }], clientAwaySeconds: ownSeconds });
        expect([taking.waiting?.until, keeping.waiting?.until]).toEqual([at(clock, poolSeconds), at(clock, ownSeconds)]);

        expect(await expectJson<PoolSettings>(200, "PATCH", settings, user.key.secret, { clientAwaySeconds: null })).toMatchObject({ clientAwaySeconds: null });
        const defaulted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        expect(defaulted.waiting?.until).toBe(at(clock, clientAwayDefaultSeconds));
        // A job whose client was already away keeps the time it was given.
        expect((await getJob(user.pool.id, user.client.secret, taking.id)).waiting?.until).toBe(at(clock, poolSeconds));
    });

    it("is seen by the pool's members and an admin, and changed by its owner and an admin alone, within its bounds", async () => {
        const owner = await newUser();
        const member = await newUser("a member");
        await addMember(owner, owner.pool.id, member);
        const settings = `/pools/${owner.pool.id}/settings`;
        for (const key of [member.key.secret, adminKey]) expect((await callJson<PoolSettings>("GET", settings, key)).status).toBe(200);
        for (const key of [owner.client.secret, owner.worker.secret]) expect((await callJson<ErrorResponse>("GET", settings, key)).status).toBe(403);
        for (const key of [member.key.secret, owner.client.secret, owner.worker.secret]) expect((await callJson<ErrorResponse>("PATCH", settings, key, { clientAwaySeconds: 600 })).status).toBe(403);
        expect(await expectJson<PoolSettings>(200, "PATCH", settings, adminKey, { clientAwaySeconds: 600 })).toMatchObject({ clientAwaySeconds: 600 });

        for (const value of [clientAwayMinSeconds - 1, clientAwayMaxSeconds + 1, 90.5, "an hour"]) {
            const refused = await callJson<ErrorResponse>("PATCH", settings, owner.key.secret, { clientAwaySeconds: value });
            expect([value, refused.status, refused.body.error.code]).toEqual([value, 400, "invalid"]);
            expect(refused.body.error.message).toContain("clientAwaySeconds");
        }
    });
});
