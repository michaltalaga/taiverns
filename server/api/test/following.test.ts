// A quest giver's one connection to a pool, over which it follows all its jobs (CONTEXT.md, decision 18): it says which
// jobs it follows, each answered with the job as it is, then gets their events until each ends.

import type { Job, Member } from "@taiverns/shared";
import { closeCodes, maxFollowedAtOnce } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addMember, at, done, expectJson, getJob, JobWatcher, newKey, newUser, postJob, progressOf, sha256Of, TestWorker, useManualClock } from "./helpers";

const photo = await sha256Of("the bytes of an input image, which only the client has");

describe("a quest giver's connection", () => {
    it("follows many jobs at once, sending each job's events to it with the job's id, and stays open as they end", async () => {
        const user = await newUser();
        const jobs: Job[] = [];
        for (let i = 0; i < 3; i++) jobs.push(await postJob(user.pool.id, user.client.secret, { kind: "test.echo" }));
        const [first, second, third] = jobs as [Job, Job, Job];
        const client = await JobWatcher.connect(user.pool.id, user.client.secret);
        await client.follow(jobs.map((job) => job.id));
        for (const job of jobs) expect((await client.expect("state")).job).toEqual(job);

        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        expect(offer.id).toBe(first.id);
        expect((await client.expect("state")).job).toMatchObject({ id: first.id, state: "leased" });
        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${second.id}/cancel`, user.client.secret);
        expect((await client.expect("end")).job).toMatchObject({ id: second.id, state: "cancelled" });
        const progress = progressOf({ stage: "run", step: 1, steps: 2 });
        await worker.heartbeat({ id: offer.id, attempt: offer.attempt, progress });
        expect((await client.expect("state")).job).toMatchObject({ id: first.id, state: "running" });
        expect(await client.expect("progress")).toEqual({ type: "progress", jobId: first.id, attempt: offer.attempt, progress });
        await done(user.pool.id, user.worker.secret, offer);
        expect((await client.expect("end")).job).toMatchObject({ id: first.id, state: "succeeded" });

        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${third.id}/cancel`, user.client.secret);
        expect((await client.expect("end")).job).toMatchObject({ id: third.id, state: "cancelled" });
        await client.follow([third.id]);
        expect((await client.expect("end")).job.id).toBe(third.id);
        worker.close();
        client.close();
    });

    it("answers each follow with the job as it is now, not with what happened before, as a quest giver that connects again needs", async () => {
        const user = await newUser();
        const running = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const ended = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        await worker.heartbeat({ id: offer.id, attempt: offer.attempt, progress: progressOf({ stage: "run" }) });
        const cancelled = await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${ended.id}/cancel`, user.client.secret);

        const client = await JobWatcher.connect(user.pool.id, user.client.secret);
        await client.follow([running.id, ended.id, running.id]);
        expect(await client.expect("end")).toEqual({ type: "end", job: cancelled });
        expect(await client.expect("state")).toEqual({ type: "state", job: await getJob(user.pool.id, user.client.secret, running.id) });
        expect(client.unread).toEqual([]);
        worker.close();
        client.close();
    });

    it("sends no more of a job's events once the quest giver stops following it", async () => {
        const user = await newUser();
        const [kept, dropped, other] = [await postJob(user.pool.id, user.client.secret, { kind: "test.echo" }), await postJob(user.pool.id, user.client.secret, { kind: "test.echo" }), await postJob(user.pool.id, user.client.secret, { kind: "test.echo" })];
        const client = await JobWatcher.connect(user.pool.id, user.client.secret);
        await client.follow([kept.id, dropped.id]);
        await client.expect("state");
        await client.expect("state");

        client.unfollow([dropped.id]);
        // Its messages are taken in order: once this follow is answered, the job above is no longer followed.
        await client.follow([other.id]);
        expect((await client.expect("state")).job.id).toBe(other.id);
        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${dropped.id}/cancel`, user.client.secret);
        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${kept.id}/cancel`, user.client.secret);
        expect((await client.expect("end")).job.id).toBe(kept.id);
        expect(client.unread).toEqual([]);
        client.close();
    });

    it("gives each of a key's connections the events of the jobs it follows, and only those", async () => {
        const user = await newUser();
        const [one, two] = [await postJob(user.pool.id, user.client.secret, { kind: "test.echo" }), await postJob(user.pool.id, user.client.secret, { kind: "test.echo" })];
        const first = await JobWatcher.open(user.pool.id, user.client.secret, one.id);
        const second = await JobWatcher.open(user.pool.id, user.client.secret, two.id);
        await first.expect("state");
        await second.expect("state");

        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${two.id}/cancel`, user.client.secret);
        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${one.id}/cancel`, user.client.secret);
        expect((await first.expect("end")).job.id).toBe(one.id);
        expect((await second.expect("end")).job.id).toBe(two.id);
        expect([first.unread, second.unread]).toEqual([[], []]);
        first.close();
        second.close();
    });

    it("refuses, job by job, the jobs it can't follow, and follows the rest", async () => {
        const user = await newUser();
        const fellow = await newUser("a fellow user");
        await addMember(user, user.pool.id, fellow);
        const fellowClient = await newKey(fellow.account.id, "client", "the fellow's quest giver", user.pool.id);
        const theirs = await postJob(user.pool.id, fellowClient.secret, { kind: "test.echo" });
        const mine = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });

        const client = await JobWatcher.connect(user.pool.id, user.client.secret);
        await client.follow(["no-such-job", theirs.id, mine.id]);
        expect(await client.expect("error")).toEqual({ type: "error", jobId: "no-such-job", code: "notFound", message: expect.any(String) });
        expect(await client.expect("error")).toEqual({ type: "error", jobId: theirs.id, code: "notFound", message: expect.any(String) });
        expect((await client.expect("state")).job.id).toBe(mine.id);
        client.close();
    });

    it("refuses a message it can't read, or too many jobs at once, and keeps the connection", async () => {
        const user = await newUser();
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const client = await JobWatcher.connect(user.pool.id, user.client.secret);
        client.sendText("not a message");
        expect(await client.expect("error")).toEqual({ type: "error", jobId: null, code: "invalid", message: expect.any(String) });
        client.sendText(JSON.stringify({ type: "follow", jobs: Array.from({ length: maxFollowedAtOnce + 1 }, () => job.id) }));
        expect(await client.expect("error")).toMatchObject({ type: "error", jobId: null, code: "invalid" });

        await client.follow(Array.from({ length: maxFollowedAtOnce }, () => job.id));
        expect((await client.expect("state")).job.id).toBe(job.id);
        expect(client.unread).toEqual([]);
        client.close();
    });

    it("is closed when its key is revoked, and the jobs it served start their time away", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [photo] }], clientAwaySeconds: 600 });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, job.id, true);
        expect((await getJob(user.pool.id, user.client.secret, job.id)).waiting?.reason).toBe("noWorkers");

        await expectJson(200, "DELETE", `/accounts/${user.account.id}/keys/${user.client.id}`, user.key.secret);
        expect((await client.closed).code).toBe(closeCodes.removed);
        expect((await getJob(user.pool.id, user.key.secret, job.id)).waiting).toEqual({ reason: "clientAway", position: 1, until: at(clock, 600) });
    });

    it("is closed when its key's account leaves the pool", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        await addMember(owner, owner.pool.id, fellow);
        const fellowClient = await newKey(fellow.account.id, "client", "the fellow's quest giver", owner.pool.id);
        const job = await postJob(owner.pool.id, fellowClient.secret, { kind: "test.echo" });
        const client = await JobWatcher.open(owner.pool.id, fellowClient.secret, job.id);
        const own = await postJob(fellow.pool.id, fellow.client.secret, { kind: "test.echo" });
        const inOwn = await JobWatcher.open(fellow.pool.id, fellow.client.secret, own.id);
        await inOwn.expect("state");

        await expectJson<Member[]>(200, "DELETE", `/pools/${owner.pool.id}/members/${fellow.account.id}`, owner.key.secret);
        expect((await client.closed).code).toBe(closeCodes.removed);
        // Its client key for its own pool keeps its connection there.
        await inOwn.follow([own.id]);
        expect((await inOwn.expect("state")).job.id).toBe(own.id);
        inOwn.close();
    });
});
