// Direct transfer: the server introduces a job's client and the worker holding it, passing their signals on, and keeps a
// job whose input files only its client has until that client is there to hand them over (DESIGN.md, "Files").

import type { ErrorResponse, Job, RunRecord, ServerMessage } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addMember, adminKey, callJson, connectStore, expectJson, getJob, JobWatcher, newKey, newUser, postJob, record, sha256Of, TestWorker, uploadTo, useManualClock } from "./helpers";

const photo = await sha256Of("the bytes of an input image, which only the client has");

describe("direct transfer", () => {
    it("passes signals between the worker holding a job and the client serving it", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        await client.expect("state");
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        await client.expect("state");

        const asked = { type: "offer", session: "one", description: { candidates: [] } };
        worker.send({ type: "signal", jobId: job.id, attempt: offer.attempt, signal: asked });
        expect(await client.expect("signal")).toEqual({ type: "signal", jobId: job.id, attempt: offer.attempt, signal: asked });
        const answered = { type: "answer", session: "one", description: { candidates: ["candidate:1 1 udp 1 192.0.2.1 9 typ host"] } };
        client.signal(job.id, offer.attempt, answered);
        expect(await worker.expect("signal")).toEqual({ type: "signal", jobId: job.id, attempt: offer.attempt, signal: answered });

        client.signal(job.id, offer.attempt + 1, { type: "for an attempt that isn't" });
        client.signal("another-job", offer.attempt, { type: "for another job" });
        worker.send({ type: "signal", jobId: job.id, attempt: offer.attempt + 1, signal: "for an attempt that isn't the worker's" });
        expect((await worker.expect("error")).code).toBe("notLeased");
        expect(worker.unread).toEqual([]);
        worker.close();
        client.close();
    });

    it("tells the worker when no client serves the job, and gives a watcher that doesn't serve no signals", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const watcher = await JobWatcher.open(user.pool.id, user.client.secret, job.id);
        await watcher.expect("state");
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        await watcher.expect("state");

        worker.send({ type: "signal", jobId: job.id, attempt: offer.attempt, signal: { type: "offer" } });
        expect(await worker.expect("clientAway")).toEqual({ type: "clientAway", jobId: job.id, attempt: offer.attempt } satisfies ServerMessage);
        expect(watcher.unread).toEqual([]);
        worker.close();
        watcher.close();
    });

    it("tells the worker when the last client serving its job goes", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        const first = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        const second = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;

        first.close();
        await first.closed;
        second.close();
        expect(await worker.expect("clientAway")).toEqual({ type: "clientAway", jobId: job.id, attempt: offer.attempt } satisfies ServerMessage);
        expect(worker.unread).toEqual([]);
        worker.close();
    });

    it("lets only a client of the job's account serve it", async () => {
        const user = await newUser();
        const stranger = await newUser("a stranger");
        const fellow = await newUser("a fellow user");
        await addMember(user, user.pool.id, fellow);
        const fellowClient = await newKey(fellow.account.id, "client", "the fellow's quest giver", user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        const events = `/pools/${user.pool.id}/events`;
        for (const [key, status] of [[adminKey, 403], [user.key.secret, 403], [user.worker.secret, 403], [stranger.client.secret, 404]] as const) {
            const refused = await callJson<ErrorResponse>("GET", events, key);
            expect([key, refused.status]).toEqual([key, status]);
        }

        const notTheirs = await JobWatcher.open(user.pool.id, fellowClient.secret, job.id, true);
        expect(await notTheirs.expect("error")).toEqual({ type: "error", jobId: job.id, code: "notFound", message: expect.any(String) });
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting?.reason).toBe("clientAway");
        notTheirs.close();
    });

    it("passes on the signals of several jobs over one client's connection, and none for a job it follows but doesn't serve", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const served = [];
        for (let i = 0; i < 2; i++) served.push(await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] }));
        const watched = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const client = await JobWatcher.connect(user.pool.id, user.client.secret);
        await client.follow(served.map((job) => job.id), true);
        await client.follow([watched.id]);
        const workers = [];
        for (const job of [...served, watched]) {
            const worker = await TestWorker.start(user.pool.id, (await newKey(user.account.id, "worker", `the peon for ${job.id}`, user.pool.id)).secret);
            const offer = (await worker.ready())!;
            workers.push({ worker, offer });
        }
        expect(workers.map(({ offer }) => offer.id).sort()).toEqual([...served, watched].map((job) => job.id).sort());

        for (const { worker, offer } of workers) worker.send({ type: "signal", jobId: offer.id, attempt: offer.attempt, signal: { type: "offer", session: offer.id } });
        const signals = [];
        while (signals.length < served.length) {
            const event = await client.next();
            if (event.type === "signal") signals.push(event);
        }
        expect(signals.map((signal) => signal.jobId).sort()).toEqual(served.map((job) => job.id).sort());
        const forWatched = workers.find(({ offer }) => offer.id === watched.id)!;
        expect(await forWatched.worker.expect("clientAway")).toEqual({ type: "clientAway", jobId: watched.id, attempt: forWatched.offer.attempt } satisfies ServerMessage);

        // Its answer for the job it only follows goes nowhere.
        client.signal(watched.id, forWatched.offer.attempt, { type: "answer" });
        for (const { worker, offer } of workers.filter(({ offer }) => offer.id !== watched.id)) {
            client.signal(offer.id, offer.attempt, { type: "answer", session: offer.id });
            expect(await worker.expect("signal")).toEqual({ type: "signal", jobId: offer.id, attempt: offer.attempt, signal: { type: "answer", session: offer.id } });
        }
        await client.follow([watched.id]);
        expect(forWatched.worker.unread).toEqual([]);
        for (const { worker } of workers) worker.close();
        client.close();
    });

    it("tells the worker when the client stops serving its job but goes on following it", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;

        await client.follow([job.id]);
        expect(await worker.expect("clientAway")).toEqual({ type: "clientAway", jobId: job.id, attempt: offer.attempt } satisfies ServerMessage);
        worker.send({ type: "signal", jobId: job.id, attempt: offer.attempt, signal: { type: "offer" } });
        expect(await worker.expect("clientAway")).toEqual({ type: "clientAway", jobId: job.id, attempt: offer.attempt } satisfies ServerMessage);
        // Its answer to the follow is the job as it is now, as at the start.
        expect([(await client.expect("state")).job.state, (await client.expect("state")).job.state, (await client.expect("state")).job.state]).toEqual(["queued", "leased", "leased"]);
        worker.close();
        client.close();
    });

    it("keeps a job whose input files only its client has until the client serves it", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }] });
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await worker.ready()).toBeNull();
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting?.reason).toBe("clientAway");

        const client = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        expect((await worker.expect("offer")).job.id).toBe(job.id);
        worker.close();
        client.close();
    });

    it("gives a job whose input files the pool's store holds to a worker with no client there", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        await connectStore(user);
        const held = await uploadTo(user, new TextEncoder().encode("an input image in the store"));
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [held] }] });
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        expect((await worker.ready())?.id).toBe(job.id);
        worker.close();
    });

    it("takes output files the store doesn't hold only when the record says they went to the client directly", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        const loot = await sha256Of("an output image, handed to the client");
        const report = (transfer: RunRecord["transfer"]) => callJson<ErrorResponse | Job>("POST", `/pools/${user.pool.id}/jobs/${job.id}/done`, user.worker.secret, { attempt: offer.attempt, result: { todos: [{ output: null, files: [loot], error: null }] }, record: { ...record, transfer } });

        for (const transfer of [null, { inputs: null, outputs: "store" as const }]) {
            const refused = await report(transfer);
            expect([transfer, refused.status, (refused.body as ErrorResponse).error.code]).toEqual([transfer, 400, "missingFiles"]);
        }
        const direct = { inputs: null, outputs: "local" as const };
        const accepted = await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${job.id}/done`, user.worker.secret, { attempt: offer.attempt, result: { todos: [{ output: null, files: [loot], error: null }] }, record: { ...record, transfer: direct } });
        expect([accepted.state, accepted.result?.todos[0]?.files, accepted.attempts[0]?.record?.transfer]).toEqual(["succeeded", [loot], direct]);
        worker.close();
    });
});
