// What the dashboard reads: who a key is, a pool's members and keys by name, the board at a glance, and pages of jobs.

import type { BoardView, ErrorResponse, Job, JobFilters, JobPage, Key, Me, Member } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import type { PoolObject } from "../src/pool-object";
import { dropColumns } from "../src/sqlite";
import { SqliteBoardStore } from "../src/sqlite-board-store";
import { addMember, addModel, adminKey, call, callJson, document, done, expectJson, filesOf, getJob, machine, newKey, newUser, poolObject, postJob, progressOf, sha256Of, TestWorker, useManualClock } from "./helpers";

const board = (poolId: string, key: string) => expectJson<BoardView>(200, "GET", `/pools/${poolId}/board`, key);

describe("the dashboard's reads", () => {
    it("tells a key who it is", async () => {
        const user = await newUser("a user to name");
        const me = await expectJson<Me>(200, "GET", "/me", user.key.secret);
        expect([me.role, me.admin, me.account, me.key?.id, me.key?.role, me.pools]).toEqual(["account", false, user.account, user.key.id, "account", [user.pool.id]]);
        expect((await expectJson<Me>(200, "GET", "/me", user.worker.secret)).key?.id).toBe(user.worker.id);
        const admin = await expectJson<Me>(200, "GET", "/me", adminKey);
        expect([admin.role, admin.admin, admin.account.role, admin.key.role, admin.pools]).toEqual(["account", true, "admin", "account", []]);
        expect((await call("GET", "/me", null)).status).toBe(401);
    });

    it("names a pool's members and the keys that act in it, for its members only", async () => {
        const ownerName = "the owner";
        const fellowName = "a fellow user";
        const owner = await newUser(ownerName);
        const fellow = await newUser(fellowName);
        const stranger = await newUser("a stranger");
        await addMember(owner, owner.pool.id, fellow);
        const members = await expectJson<Member[]>(200, "GET", `/pools/${owner.pool.id}/members`, fellow.key.secret);
        expect(members.map((member) => [member.accountId, member.name])).toEqual([[owner.account.id, ownerName], [fellow.account.id, fellowName]]);

        const keys = await expectJson<Key[]>(200, "GET", `/pools/${owner.pool.id}/keys`, fellow.key.secret);
        expect(keys.map((key) => [key.id, key.name, key.role])).toEqual([[owner.client.id, owner.client.name, "client"], [owner.worker.id, owner.worker.name, "worker"], [fellow.worker.id, fellow.worker.name, "worker"]]);
        expect(keys.some((key) => "secret" in key || "hash" in key)).toBe(false);
        expect((await callJson<ErrorResponse>("GET", `/pools/${owner.pool.id}/keys`, stranger.key.secret)).status).toBe(404);
    });

    it("shows queued jobs in line order, with why each waits", async () => {
        const user = await newUser();
        const batch = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const interactive = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", priority: { class: "interactive", value: 0 } });
        const urgentBatch = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", priority: { class: "batch", value: 5 } });
        let view = await board(user.pool.id, user.key.secret);
        expect(view.queued.map((job) => [job.id, job.waiting])).toEqual([
            [interactive.id, { reason: "noWorkers", position: 1 }],
            [urgentBatch.id, { reason: "noWorkers", position: 2 }],
            [batch.id, { reason: "noWorkers", position: 3 }],
        ]);
        expect(view.counts).toEqual({ queued: 3, leased: 0, running: 0, succeeded: 0, failed: 0, cancelled: 0 });

        const worker = await TestWorker.connect(user.pool.id, user.worker.secret);
        expect((await board(user.pool.id, user.key.secret)).workers.map((status) => [status.id, status.activity])).toEqual([[user.worker.id, "connecting"]]);
        await worker.register();
        const otherKind = await postJob(user.pool.id, user.client.secret, { kind: "image.edit" });
        const tooBig = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", requirements: { vramGb: machine.gpus[0]!.vramTotalGb + 1 } });
        view = await board(user.pool.id, user.key.secret);
        expect(view.workers.map((status) => [status.id, status.activity])).toEqual([[user.worker.id, "busy"]]);
        expect(Object.fromEntries(view.queued.map((job) => [job.id, job.waiting]))).toEqual({
            [interactive.id]: { reason: "busy", position: 1 },
            [urgentBatch.id]: { reason: "busy", position: 2 },
            [batch.id]: { reason: "busy", position: 3 },
            [otherKind.id]: { reason: "noPlugin", position: 4 },
            [tooBig.id]: { reason: "requirements", position: 5 },
        });
        worker.close();
    });

    it("shows what each worker is doing, its job and how its attempts ended", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const model = await addModel(user.pool.id, user.key.secret, "my-image-model");
        const other = await addModel(user.pool.id, user.key.secret, "my-other-model");
        const unknownFile = await sha256Of("a file of another pool's model");
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name });
        const cache = { usedBytes: 3000, budgetBytes: 10_000 };
        const worker = await TestWorker.start(user.pool.id, user.worker.secret, { loadedFiles: filesOf(model), filesOnDisk: [...filesOf(model), ...filesOf(other), unknownFile], cache });
        const offer = (await worker.ready())!;
        let view = await board(user.pool.id, user.key.secret);
        const [leased] = view.workers;
        const ref = (version: typeof model) => ({ name: version.name, version: version.version });
        expect([leased?.id, leased?.activity, leased?.job?.id, leased?.job?.state, leased?.loadedModel]).toEqual([user.worker.id, "working", posted.id, "leased", ref(model)]);
        expect([leased?.modelsOnDisk, leased?.filesOnDisk, leased?.cache]).toEqual([[ref(model), ref(other)], 3, cache]);

        const progress = progressOf({ stage: "run", step: 2, steps: 4, message: "halfway" });
        await worker.heartbeat({ id: offer.id, attempt: 1, progress });
        view = await board(user.pool.id, user.key.secret);
        expect([view.workers[0]?.job?.state, view.workers[0]?.job?.progress]).toEqual(["running", progress]);
        expect(view.active.map((job) => [job.id, job.worker, job.lastWorker, job.attemptCount])).toEqual([[posted.id, user.worker.id, user.worker.id, 1]]);

        clock.advance(10);
        await done(user.pool.id, user.worker.secret, offer);
        expect(await worker.ready()).toBeNull();
        view = await board(user.pool.id, user.key.secret);
        expect([view.workers[0]?.activity, view.workers[0]?.readySince, view.workers[0]?.stats]).toEqual(["idle", new Date(clock.time).toISOString(), { succeeded: 1, failed: 0, lost: 0, averageMs: 10_000 }]);
        expect([view.lastDay, view.recent.map((job) => [job.id, job.state, job.worker, job.lastWorker])]).toEqual([{ succeeded: 1, failed: 0, cancelled: 0 }, [[posted.id, "succeeded", null, user.worker.id]]]);

        worker.close();
        await worker.closed;
        expect((await board(user.pool.id, user.key.secret)).workers.map((status) => status.activity)).toEqual(["offline"]);
    });

    it("names the worker that ran an ended job, also on a board made before it kept that", async () => {
        const user = await newUser();
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        await done(user.pool.id, user.worker.secret, (await worker.ready())!);
        const ranBy = async () => (await board(user.pool.id, user.key.secret)).recent.map((job) => [job.id, job.lastWorker]);
        expect(await ranBy()).toEqual([[posted.id, user.worker.id]]);

        await runInDurableObject(poolObject(user.pool.id), (_: PoolObject, state: DurableObjectState) => {
            state.storage.sql.exec("drop index jobs_by_last_worker");
            dropColumns(state.storage.sql, "jobs", ["last_worker_id"]);
            new SqliteBoardStore(state.storage.sql);
        });
        expect(await ranBy()).toEqual([[posted.id, user.worker.id]]);
        worker.close();
    });

    it("keeps when a job's latest try started, once it has ended too, and none while it waits for another try", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const jobs = `/pools/${user.pool.id}/jobs`;
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const after = (seconds: number) => new Date(Date.parse(posted.createdAt) + seconds * 1000).toISOString();
        const times = async () => {
            const [listed] = (await expectJson<JobPage>(200, "GET", jobs, user.key.secret)).jobs;
            const job = await getJob(user.pool.id, user.client.secret, posted.id);
            return [listed?.startedAt, listed?.endedAt, job.startedAt, job.endedAt];
        };
        expect(await times()).toEqual([null, null, null, null]);

        clock.advance(5);
        const first = (await worker.ready())!;
        expect(await times()).toEqual([after(5), null, after(5), null]);
        clock.advance(5);
        await expectJson<Job>(200, "POST", `${jobs}/${first.id}/failed`, user.worker.secret, { attempt: first.attempt, error: { message: "Out of memory.", retryable: true } });
        expect(await times()).toEqual([null, null, null, null]);

        clock.advance(5);
        const second = (await worker.ready())!;
        clock.advance(10);
        await done(user.pool.id, user.worker.secret, second);
        expect(await times()).toEqual([after(15), after(25), after(15), after(25)]);
        worker.close();
    });

    it("keeps no start for a job cancelled while it waited for another try, also on a board made before it kept starts", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const jobs = `/pools/${user.pool.id}/jobs`;
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const ran = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        clock.advance(5);
        await done(user.pool.id, user.worker.secret, (await worker.ready())!);
        const retried = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const offer = (await worker.ready())!;
        await expectJson<Job>(200, "POST", `${jobs}/${offer.id}/failed`, user.worker.secret, { attempt: offer.attempt, error: { message: "Out of memory.", retryable: true } });
        await expectJson<Job>(200, "POST", `${jobs}/${retried.id}/cancel`, user.client.secret);
        const cancelledRunning = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        clock.advance(5);
        expect((await worker.ready())?.id).toBe(cancelledRunning.id);
        await expectJson<Job>(200, "POST", `${jobs}/${cancelledRunning.id}/cancel`, user.client.secret);
        await worker.expect("cancel");
        const running = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        clock.advance(5);
        expect((await worker.ready())?.id).toBe(running.id);
        const neverTaken = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const starts = async () => Object.fromEntries((await expectJson<JobPage>(200, "GET", jobs, user.key.secret)).jobs.map((job) => [job.id, job.startedAt]));
        const kept = await starts();
        expect([kept[ran.id], kept[retried.id], kept[cancelledRunning.id], kept[running.id], kept[neverTaken.id]].map((start) => start !== null)).toEqual([true, false, true, true, false]);

        await runInDurableObject(poolObject(user.pool.id), (_: PoolObject, state: DurableObjectState) => {
            dropColumns(state.storage.sql, "jobs", ["started_at"]);
            new SqliteBoardStore(state.storage.sql);
        });
        expect(await starts()).toEqual(kept);
        worker.close();
    });

    it("shows each GPU's free VRAM from the latest heartbeat, and none where the driver doesn't say", async () => {
        const user = await newUser();
        const [known, unknown] = [{ ...machine.gpus[0]!, vramFreeGb: 6 }, { ...machine.gpus[0]!, name: "a GPU that doesn't say", vramFreeGb: null }];
        const worker = await TestWorker.start(user.pool.id, user.worker.secret, { machine: { ...machine, gpus: [known, unknown] } });
        const free = (await board(user.pool.id, user.key.secret)).workers[0]?.machine?.gpus.map((gpu) => gpu.vramFreeGb);
        expect(free).toEqual([known.vramFreeGb, null]);

        const now = [known.vramFreeGb - 1, null];
        worker.send({ type: "heartbeat", job: null, loadedFiles: [], freeMemory: { ramGb: machine.ramFreeGb, vramGb: now } });
        await worker.expect("heartbeatAck");
        expect((await board(user.pool.id, user.key.secret)).workers[0]?.machine?.gpus.map((gpu) => gpu.vramFreeGb)).toEqual(now);
        worker.close();
    });

    it("lists the pool's jobs newest first, a page at a time, by state", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const first = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const second = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const third = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        await expectJson<Job>(200, "POST", `${jobs}/${second.id}/cancel`, user.client.secret);

        const page = await expectJson<JobPage>(200, "GET", `${jobs}?limit=2`, user.key.secret);
        expect([page.jobs.map((job) => job.id), page.next]).toEqual([[third.id, second.id], second.id]);
        expect(page.jobs[0]?.waiting).toEqual({ reason: "noWorkers", position: 2 });
        expect((await getJob(user.pool.id, user.client.secret, first.id)).waiting).toEqual({ reason: "noWorkers", position: 1 });
        const last = await expectJson<JobPage>(200, "GET", `${jobs}?limit=2&before=${page.next}`, user.key.secret);
        expect([last.jobs.map((job) => job.id), last.next]).toEqual([[first.id], null]);
        const cancelled = await expectJson<JobPage>(200, "GET", `${jobs}?state=cancelled&state=failed`, user.key.secret);
        expect(cancelled.jobs.map((job) => [job.id, job.state, job.lastWorker])).toEqual([[second.id, "cancelled", null]]);
        expect((await callJson<ErrorResponse>("GET", `${jobs}?state=lost`, user.key.secret)).body.error.code).toBe("invalid");
    });

    it("lists the jobs a worker holds, or ran the last attempt of once they ended, and none it gave back to the queue", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const jobs = `/pools/${user.pool.id}/jobs`;
        const other = await newKey(user.account.id, "worker", "another peon", user.pool.id);
        const [first, second] = [await TestWorker.start(user.pool.id, user.worker.secret), await TestWorker.start(user.pool.id, other.secret)];
        const ranByFirst = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        await done(user.pool.id, user.worker.secret, (await first.ready())!);
        const ranBySecond = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        await done(user.pool.id, other.secret, (await second.ready())!);
        const heldBySecond = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        expect((await second.ready())?.id).toBe(heldBySecond.id);
        const givenBack = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const offer = (await first.ready())!;
        expect(offer.id).toBe(givenBack.id);
        const requeued = await expectJson<Job>(200, "POST", `${jobs}/${offer.id}/failed`, user.worker.secret, { attempt: offer.attempt, error: { message: "Out of memory.", retryable: true } });
        expect(requeued.state).toBe("queued");
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });

        const listed = async (search: string) => (await expectJson<JobPage>(200, "GET", `${jobs}?${search}`, user.key.secret)).jobs.map((job) => job.id);
        expect(await listed(`worker=${user.worker.id}`)).toEqual([ranByFirst.id]);
        expect(await listed(`worker=${other.id}`)).toEqual([heldBySecond.id, ranBySecond.id]);
        expect(await listed(`worker=${other.id}&state=succeeded`)).toEqual([ranBySecond.id]);
        expect(await listed(`worker=${other.id}&limit=1&before=${heldBySecond.id}`)).toEqual([ranBySecond.id]);
        expect(await listed(`worker=${user.client.id}`)).toEqual([]);
        expect((await callJson<ErrorResponse>("GET", `${jobs}?worker=`, user.key.secret)).body.error.code).toBe("invalid");
        first.close();
        second.close();
    });

    it("lists the pool's jobs by kind and by model, whatever its version", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const model = await addModel(user.pool.id, user.key.secret, "my-image-model");
        const echo = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const other = await postJob(user.pool.id, user.client.secret, { kind: "test.other" });
        const first = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name });
        await addModel(user.pool.id, user.key.secret, model.name, { defaults: { steps: 4 } });
        const second = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name });

        const listed = async (search: string) => (await expectJson<JobPage>(200, "GET", `${jobs}?${search}`, user.key.secret)).jobs.map((job) => job.id);
        expect(await listed("kind=test.echo")).toEqual([second.id, first.id, echo.id]);
        expect(await listed("kind=test.other")).toEqual([other.id]);
        expect(await listed(`model=${model.name}`)).toEqual([second.id, first.id]);
        expect(await listed(`model=${model.name}&kind=test.other`)).toEqual([]);
        expect(await listed("model=my-other-model")).toEqual([]);
        for (const search of ["kind=", "model="]) expect((await callJson<ErrorResponse>("GET", `${jobs}?${search}`, user.key.secret)).body.error.code).toBe("invalid");
    });

    it("names the kinds, models and tags of the pool's jobs, each once, until only deleted jobs have them", async () => {
        const user = await newUser();
        const filters = `/pools/${user.pool.id}/job-filters`;
        const model = await addModel(user.pool.id, user.key.secret, "my-image-model");
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name, tags: ["project b", "project a"] });
        const deleted = await postJob(user.pool.id, user.client.secret, { kind: "test.other", tags: ["project a", "project c"] });
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const named = () => expectJson<JobFilters>(200, "GET", filters, user.key.secret);
        expect(await named()).toEqual({ kinds: ["test.echo", "test.other"], models: [model.name], tags: ["project a", "project b", "project c"] });

        await expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${deleted.id}/cancel`, user.client.secret);
        await expectJson<Job>(200, "DELETE", `/pools/${user.pool.id}/jobs/${deleted.id}`, user.key.secret);
        const after = await named();
        expect(after).toEqual({ kinds: ["test.echo"], models: [model.name], tags: ["project a", "project b"] });

        await runInDurableObject(poolObject(user.pool.id), (_: PoolObject, state: DurableObjectState) => {
            for (const trigger of ["job_filter_values_on_insert", "job_filter_values_on_update", "job_filter_values_on_delete"]) state.storage.sql.exec(`drop trigger ${trigger}`);
            state.storage.sql.exec("drop table job_filter_values");
            new SqliteBoardStore(state.storage.sql);
        });
        expect(await named()).toEqual(after);
        expect((await callJson<ErrorResponse>("GET", filters, user.client.secret)).status).toBe(403);
    });

    it("lets a member's account key read every job of the pool, and cancel only its own account's", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        const stranger = await newUser("a stranger");
        await addMember(owner, owner.pool.id, fellow);
        const fellowClient = await expectJson<{ secret: string }>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: owner.pool.id });
        const todos = [{ input: await document("the fellow's"), files: [] }];
        const posted = await postJob(owner.pool.id, fellowClient.secret, { kind: "test.echo", todos });
        const jobs = `/pools/${owner.pool.id}/jobs`;

        expect((await getJob(owner.pool.id, owner.key.secret, posted.id)).todos).toEqual(todos);
        expect((await callJson<ErrorResponse>("POST", `${jobs}/${posted.id}/cancel`, owner.key.secret)).body.error.code).toBe("forbidden");
        expect((await expectJson<Job>(200, "POST", `${jobs}/${posted.id}/cancel`, fellow.key.secret)).state).toBe("cancelled");

        for (const key of [owner.client.secret, owner.worker.secret]) expect((await callJson<ErrorResponse>("GET", `/pools/${owner.pool.id}/board`, key)).status).toBe(403);
        expect((await callJson<ErrorResponse>("GET", jobs, owner.worker.secret)).status).toBe(403);
        expect((await expectJson<JobPage>(200, "GET", jobs, owner.client.secret)).jobs).toEqual([]);
        expect((await callJson<ErrorResponse>("GET", `/pools/${owner.pool.id}/board`, stranger.key.secret)).status).toBe(404);
        expect((await board(owner.pool.id, adminKey)).recent.map((job) => job.id)).toEqual([posted.id]);
    });
});
