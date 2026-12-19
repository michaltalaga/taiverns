// What a pool deletes from its store, and when (CONTEXT.md, decision 61; DESIGN.md, "Files", "Deleting files"): the
// files nothing names any more, once the pool's times have passed; never one a job or a model version still names.

import type { ErrorResponse, Job, JsonFile, ModelVersion, PoolSettings, PoolStorage, TodoResult, UploadResponse } from "@taiverns/shared";
import { keepInputsDefaultSeconds, keepModelFilesDefaultSeconds, keepOutputsDefaultSeconds, keepUnusedSeconds } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import type { PoolObject } from "../src/pool-object";
import { SqliteBoardStore } from "../src/sqlite-board-store";
import { claimPrefix, deleteBatch, fileKey, retryMs, sweepGapMs } from "../src/storage";
import type { FakeS3 } from "./fake-s3";
import { addModel, call, callJson, connectStore, done, expectJson, getJob, type ManualClock, newUser, poolObject, postJob, runAlarm, TestWorker, testPlugin, uploadTo, useManualClock, useStoreFetch, type User } from "./helpers";

const day = 24 * 60 * 60;
/** A sweep that found nothing due yet comes again no sooner than this, in seconds. */
const sweepGap = sweepGapMs / 1000;

function bytesOf(text: string): Uint8Array {
    return new TextEncoder().encode(text);
}

/** A pool with a store of its own, already marked as the pool's a day ago, so that it deletes what is due. */
async function poolWithStore(): Promise<{ user: User; clock: ManualClock; fake: FakeS3 }> {
    const user = await newUser();
    const clock = await useManualClock(user.pool.id);
    const fake = await connectStore(user);
    await uploadTo(user, bytesOf(`what makes the pool wake ${crypto.randomUUID()}`));
    expect(await runAlarm(user.pool.id)).toBe(true);
    expect(marks(fake)).toHaveLength(1);
    clock.advance(day + keepUnusedSeconds);
    await runAlarm(user.pool.id);
    return { user, clock, fake };
}

function marks(fake: FakeS3): string[] {
    return [...fake.objects.keys()].filter((key) => key.startsWith(claimPrefix));
}

function holds(fake: FakeS3, sha256: string): boolean {
    return fake.objects.has(fileKey(sha256));
}

async function upload(user: User, text: string): Promise<JsonFile> {
    const bytes = bytesOf(text);
    return { sha256: await uploadTo(user, bytes), size: bytes.length };
}

/** Runs the job to its end on a worker, with these results, the outputs in the pool's store. */
async function runToEnd(user: User, job: Job, results: TodoResult[]): Promise<Job> {
    const worker = await TestWorker.start(user.pool.id, user.worker.secret);
    const offer = (await worker.ready())!;
    expect(offer.id).toBe(job.id);
    const ended = await done(user.pool.id, user.worker.secret, offer, results);
    worker.close();
    return ended;
}

function cancel(user: User, job: Job): Promise<Job> {
    return expectJson<Job>(200, "POST", `/pools/${user.pool.id}/jobs/${job.id}/cancel`, user.client.secret);
}

function settings(user: User, change: Partial<PoolSettings>): Promise<PoolSettings> {
    return expectJson<PoolSettings>(200, "PATCH", `/pools/${user.pool.id}/settings`, user.key.secret, change);
}

function storage(user: User): Promise<PoolStorage> {
    return expectJson<PoolStorage>(200, "GET", `/pools/${user.pool.id}/storage`, user.key.secret);
}

describe("deleting files", () => {
    it("deletes a job's inputs and outputs once the pool's times have passed since it ended, and answers for them as gone", async () => {
        const { user, clock, fake } = await poolWithStore();
        const input = await upload(user, JSON.stringify({ prompt: "a fox" }));
        const picture = await upload(user, "a picture to edit");
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input, files: [picture.sha256] }] });
        expect(job.keptUntil).toBeNull();
        const output = await upload(user, JSON.stringify({ output: "a fox, edited", seed: 7 }));
        const loot = await upload(user, "the picture, edited");
        const ended = await runToEnd(user, job, [{ output, files: [loot.sha256], error: null }]);
        expect(ended.keptUntil).toEqual({ inputs: new Date(clock.time + keepInputsDefaultSeconds * 1000).toISOString(), outputs: new Date(clock.time + keepOutputsDefaultSeconds * 1000).toISOString() });
        const all = [input, picture, output, loot].map((file) => file.sha256);

        clock.advance(keepInputsDefaultSeconds - 1);
        await runAlarm(user.pool.id);
        expect(all.map((sha256) => holds(fake, sha256))).toEqual([true, true, true, true]);

        // They go at the next sweep, which waits a while for whatever else falls due.
        clock.advance(sweepGap);
        await runAlarm(user.pool.id);
        expect(all.map((sha256) => holds(fake, sha256))).toEqual([false, false, false, false]);
        for (const sha256 of all) {
            expect((await call("HEAD", `/pools/${user.pool.id}/files/${sha256}`, user.client.secret)).status).toBe(410);
            const read = await callJson<ErrorResponse>("GET", `/pools/${user.pool.id}/files/${sha256}`, user.client.secret);
            expect([read.status, read.body.error.code]).toEqual([410, "gone"]);
        }
        // The record stays, with every hash.
        const record = await getJob(user.pool.id, user.client.secret, job.id);
        expect([record.todos, record.result]).toEqual([job.todos, ended.result]);

        // Uploaded again, to replay the job, it is held again: for a day, though the job's time for it ran out, for a new job to name it.
        expect((await upload(user, "a picture to edit")).sha256).toBe(picture.sha256);
        const head = async () => (await call("HEAD", `/pools/${user.pool.id}/files/${picture.sha256}`, user.client.secret)).status;
        await runAlarm(user.pool.id);
        expect([await head(), holds(fake, picture.sha256)]).toEqual([200, true]);
        clock.advance(keepUnusedSeconds + 1);
        await runAlarm(user.pool.id);
        expect([await head(), holds(fake, picture.sha256)]).toEqual([410, false]);
    });

    it("keeps a file while any job still names it, open or not yet past its time", async () => {
        const { user, clock, fake } = await poolWithStore();
        const shared = await upload(user, "a picture two jobs share");
        const first = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [shared.sha256] }] });
        const second = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [shared.sha256] }] });
        await cancel(user, first);

        clock.advance(keepInputsDefaultSeconds + day);
        await runAlarm(user.pool.id);
        expect(holds(fake, shared.sha256)).toBe(true);

        await cancel(user, second);
        clock.advance(keepInputsDefaultSeconds - 1);
        await runAlarm(user.pool.id);
        expect(holds(fake, shared.sha256)).toBe(true);
        clock.advance(2);
        await runAlarm(user.pool.id);
        expect(holds(fake, shared.sha256)).toBe(false);
    });

    it("keeps a model version's files while it isn't removed, and for the pool's time after, even once the jobs that named them went", async () => {
        const { user, clock, fake } = await poolWithStore();
        const weights = await upload(user, "the weights of a model of the pool's own");
        const file = { role: "weights", sha256: weights.sha256, size: weights.size, url: null };
        const first = await addModel(user.pool.id, user.key.secret, "my-model", { files: [file] });
        // A job may have the model's file as an input too: one file, named by both.
        await cancel(user, await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [weights.sha256] }] }));
        await addModel(user.pool.id, user.key.secret, "my-model", { files: [file], defaults: { steps: 2 } });

        clock.advance(keepInputsDefaultSeconds + day);
        await runAlarm(user.pool.id);
        expect(holds(fake, weights.sha256)).toBe(true);

        // The second version names the file too: removing the first leaves it named.
        await expectJson<ModelVersion>(200, "DELETE", `/pools/${user.pool.id}/models/my-model/versions/${first.version}`, user.key.secret);
        clock.advance(keepModelFilesDefaultSeconds + day);
        await runAlarm(user.pool.id);
        expect(holds(fake, weights.sha256)).toBe(true);

        await expectJson(200, "DELETE", `/pools/${user.pool.id}/models/my-model`, user.key.secret);
        clock.advance(keepModelFilesDefaultSeconds - 1);
        await runAlarm(user.pool.id);
        expect(holds(fake, weights.sha256)).toBe(true);
        clock.advance(2);
        await runAlarm(user.pool.id);
        expect(holds(fake, weights.sha256)).toBe(false);
        expect((await storage(user)).recent.find((deleted) => deleted.sha256 === weights.sha256)?.keptFor).toBe("model");
    });

    it("deletes a deleted job's inputs and loot at its next wake, but for a file another job still names, and says why", async () => {
        const { user, fake } = await poolWithStore();
        const input = await upload(user, JSON.stringify({ prompt: "a fox to forget" }));
        const shared = await upload(user, "a picture another job needs too");
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input, files: [shared.sha256] }] });
        const other = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [shared.sha256] }] });
        const loot = await upload(user, "the fox, drawn");
        await runToEnd(user, job, [{ output: null, files: [loot.sha256], error: null }]);
        await runAlarm(user.pool.id);
        expect([input, shared, loot].map((file) => holds(fake, file.sha256))).toEqual([true, true, true]);

        await expectJson<Job>(200, "DELETE", `/pools/${user.pool.id}/jobs/${job.id}`, user.key.secret);
        expect(await runAlarm(user.pool.id)).toBe(true);
        expect([input, shared, loot].map((file) => holds(fake, file.sha256))).toEqual([false, true, false]);
        const read = await callJson<ErrorResponse>("GET", `/pools/${user.pool.id}/files/${loot.sha256}`, user.client.secret);
        expect([read.status, read.body.error.code]).toEqual([410, "gone"]);
        expect((await storage(user)).recent.filter((file) => file.sha256 === input.sha256 || file.sha256 === loot.sha256).map((file) => file.keptFor)).toEqual(["deleted", "deleted"]);
        expect((await getJob(user.pool.id, user.client.secret, other.id)).state).toBe("queued");
    });

    it("deletes a file nothing named a day after it came, and one an upload link names once the link expires", async () => {
        const { user, clock, fake } = await poolWithStore();
        const unused = await upload(user, "a file no job came for");
        clock.advance(keepUnusedSeconds - 1);
        await runAlarm(user.pool.id);
        expect(holds(fake, unused.sha256)).toBe(true);
        clock.advance(sweepGap);
        await runAlarm(user.pool.id);
        expect(holds(fake, unused.sha256)).toBe(false);
        expect((await storage(user)).recent[0]).toMatchObject({ sha256: unused.sha256, keptFor: "unused" });

        // A file the pool holds but its store lacks, as after its owner connected another, is uploaded again: the link names it while it lasts.
        const again = await upload(user, "a file its store lost");
        fake.objects.delete(fileKey(again.sha256));
        clock.advance(keepUnusedSeconds - 60);
        const plan = await expectJson<UploadResponse>(200, "POST", `/pools/${user.pool.id}/files`, user.client.secret, { sha256: again.sha256, size: again.size });
        const head = () => call("HEAD", `/pools/${user.pool.id}/files/${again.sha256}`, user.client.secret).then((response) => response.status);
        clock.advance(120);
        await runAlarm(user.pool.id);
        expect(await head()).toBe(404);
        clock.time = Date.parse(plan.upload!.expiresAt) + sweepGapMs;
        await runAlarm(user.pool.id);
        expect(await head()).toBe(410);
    });

    it("waits a day after it first marks its bucket before it deletes anything from it", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const fake = await connectStore(user);
        const unused = await upload(user, "a file no job came for");
        clock.advance(2 * day);
        await runAlarm(user.pool.id);
        expect([marks(fake).length, holds(fake, unused.sha256)]).toEqual([1, true]);
        expect((await storage(user)).deletesFrom).toBe(new Date(clock.time + day * 1000).toISOString());

        clock.advance(day - 1);
        await runAlarm(user.pool.id);
        expect(holds(fake, unused.sha256)).toBe(true);
        clock.advance(1);
        await runAlarm(user.pool.id);
        expect(holds(fake, unused.sha256)).toBe(false);
    });

    it("deletes a few files at a time, and wakes again soon for the rest", async () => {
        const { user, clock, fake } = await poolWithStore();
        const files: string[] = [];
        for (let index = 0; index <= deleteBatch; index++) files.push((await upload(user, `file ${index}`)).sha256);
        clock.advance(keepUnusedSeconds + 1);
        await runAlarm(user.pool.id);
        expect(files.filter((sha256) => holds(fake, sha256))).toHaveLength(1);
        clock.advance(1);
        await runAlarm(user.pool.id);
        expect(files.filter((sha256) => holds(fake, sha256))).toHaveLength(0);
        expect((await storage(user)).deleted.files).toBeGreaterThanOrEqual(files.length);
    });
});

describe("a pool's times", () => {
    it("are its owner's, from none to ten years, loot from an hour, and a null goes back to the server's", async () => {
        const user = await newUser();
        const path = `/pools/${user.pool.id}/settings`;
        expect(await expectJson<PoolSettings>(200, "GET", path, user.key.secret)).toMatchObject({ keepInputsSeconds: null, keepOutputsSeconds: null, keepModelFilesSeconds: null });
        expect(await settings(user, { keepInputsSeconds: 0, keepOutputsSeconds: 3600, keepModelFilesSeconds: 0 })).toMatchObject({ keepInputsSeconds: 0, keepOutputsSeconds: 3600, keepModelFilesSeconds: 0 });
        expect((await storage(user)).times).toEqual({ inputsSeconds: 0, outputsSeconds: 3600, modelFilesSeconds: 0, unusedSeconds: keepUnusedSeconds });
        for (const wrong of [{ keepOutputsSeconds: 3599 }, { keepInputsSeconds: -1 }, { keepModelFilesSeconds: 11 * 365 * day }, { keepInputsSeconds: 1.5 }]) {
            expect((await callJson<ErrorResponse>("PATCH", path, user.key.secret, wrong)).body.error.code).toBe("invalid");
        }
        expect((await callJson<ErrorResponse>("PATCH", path, user.client.secret, { keepInputsSeconds: 0 })).status).toBe(403);
        expect(await settings(user, { keepInputsSeconds: null })).toMatchObject({ keepInputsSeconds: null, keepOutputsSeconds: 3600 });
        expect((await storage(user)).times.inputsSeconds).toBe(keepInputsDefaultSeconds);
    });

    it("decide what goes: inputs as the job ends when the owner keeps none, and a changed time applies to jobs already ended", async () => {
        const { user, clock, fake } = await poolWithStore();
        await settings(user, { keepInputsSeconds: 0, keepOutputsSeconds: 2 * 3600 });
        const input = await upload(user, "an input kept for no time");
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [input.sha256] }] });
        const loot = await upload(user, "loot kept two hours");
        const ended = await runToEnd(user, job, [{ output: null, files: [loot.sha256], error: null }]);
        expect(ended.keptUntil).toEqual({ inputs: new Date(clock.time).toISOString(), outputs: new Date(clock.time + 2 * 3600 * 1000).toISOString() });
        await runAlarm(user.pool.id);
        expect([holds(fake, input.sha256), holds(fake, loot.sha256)]).toEqual([false, true]);

        clock.advance(3600);
        await runAlarm(user.pool.id);
        expect(holds(fake, loot.sha256)).toBe(true);
        await settings(user, { keepOutputsSeconds: 3600 });
        await runAlarm(user.pool.id);
        expect(holds(fake, loot.sha256)).toBe(false);
    });
});

describe("a pool's store, when it can't delete", () => {
    it("deletes nothing from a bucket another pool marked as its own too, until that pool lets it go", async () => {
        const { user, clock, fake } = await poolWithStore();
        const other = await newUser("another user");
        await useManualClock(other.pool.id);
        await useStoreFetch(other.pool.id, fake.fetch);
        const { endpoint, bucket, accessKeyId, secretAccessKey, region } = fake.credentials;
        await expectJson(201, "PUT", `/pools/${other.pool.id}/store`, other.key.secret, { endpoint, bucket, accessKeyId, secretAccessKey, region });
        await uploadTo(other, bytesOf("what makes the other pool wake"));
        await runAlarm(other.pool.id);
        expect(marks(fake)).toHaveLength(2);

        const unused = await upload(user, "a file the other pool may hold too");
        clock.advance(keepUnusedSeconds + 1);
        await runAlarm(user.pool.id);
        expect(holds(fake, unused.sha256)).toBe(true);
        expect((await storage(user)).problem?.code).toBe("sharedBucket");

        await expectJson(200, "DELETE", `/pools/${other.pool.id}/store`, other.key.secret);
        expect(marks(fake)).toHaveLength(1);
        clock.advance(retryMs / 1000);
        await runAlarm(user.pool.id);
        expect(holds(fake, unused.sha256)).toBe(false);
        expect((await storage(user)).problem).toBeNull();
    });

    it("holds a file again when the store won't delete its bytes, says why, and tries again later", async () => {
        const { user, clock, fake } = await poolWithStore();
        const unused = await upload(user, "a file the store won't let go of");
        const before = await storage(user);
        await useStoreFetch(user.pool.id, async (request) => (request.method === "DELETE" ? new Response("<Error><Code>AccessDenied</Code><Message>No deleting.</Message></Error>", { status: 403 }) : fake.fetch(request)));
        clock.advance(keepUnusedSeconds + 1);
        await runAlarm(user.pool.id);
        const refused = await storage(user);
        expect([refused.problem?.code, refused.held, refused.deleted, holds(fake, unused.sha256)]).toEqual(["storeUnreachable", before.held, before.deleted, true]);
        expect((await call("HEAD", `/pools/${user.pool.id}/files/${unused.sha256}`, user.client.secret)).status).toBe(200);

        await useStoreFetch(user.pool.id, fake.fetch);
        clock.advance(retryMs / 1000);
        await runAlarm(user.pool.id);
        expect(holds(fake, unused.sha256)).toBe(false);
        expect((await storage(user)).problem).toBeNull();
    });

    it("aborts an upload in parts never completed, once its link expires", async () => {
        const { user, clock, fake } = await poolWithStore();
        const size = 7 * 1024 * 1024;
        const plan = await expectJson<UploadResponse>(200, "POST", `/pools/${user.pool.id}/files`, user.client.secret, { sha256: "ab".repeat(32), size });
        expect([plan.upload!.parts.length > 1, fake.uploadIds().length]).toEqual([true, 1]);
        clock.time = Date.parse(plan.upload!.expiresAt) + 1;
        await runAlarm(user.pool.id);
        expect(fake.uploadIds()).toEqual([]);
    });
});

describe("a pool's storage, as its owner sees it", () => {
    it("shows the times, what the store holds, what goes soon and what went, to the owner alone", async () => {
        const { user, clock } = await poolWithStore();
        const before = await storage(user);
        const soon = await upload(user, "a file that goes within the day");
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [(await upload(user, "an input")).sha256] }] });
        const shown = await storage(user);
        expect(shown.held).toEqual({ files: before.held.files + 2, bytes: before.held.bytes + soon.size + "an input".length });
        expect(shown.next.map((file) => file.sha256)).toEqual([soon.sha256]);
        expect([shown.due.day.files, shown.due.week.files]).toEqual([1, 1]);
        await cancel(user, job);
        expect((await storage(user)).next.map((file) => file.keptFor)).toEqual(["unused", "input"]);

        clock.advance(keepUnusedSeconds + 1);
        await runAlarm(user.pool.id);
        const after = await storage(user);
        expect([after.deleted.files, after.recent[0]?.sha256]).toEqual([before.deleted.files + 1, soon.sha256]);
        for (const key of [user.client.secret]) expect((await callJson<ErrorResponse>("GET", `/pools/${user.pool.id}/storage`, key)).status).toBe(403);
    });
});

describe("removing model versions", () => {
    it("is the owner's: a removed version stays as a record, its number never given again, and no new job runs with it", async () => {
        const user = await newUser();
        const models = `/pools/${user.pool.id}/models/my-model`;
        const first = await addModel(user.pool.id, user.key.secret, "my-model");
        const second = await addModel(user.pool.id, user.key.secret, "my-model", { defaults: { steps: 2 } });

        expect((await callJson<ErrorResponse>("DELETE", `${models}/versions/${second.version}`, user.key.secret)).body.error.code).toBe("conflict");
        expect((await callJson<ErrorResponse>("DELETE", `${models}/versions/${first.version}`, user.client.secret)).status).toBe(403);
        expect(await expectJson<ModelVersion>(200, "DELETE", `${models}/versions/${first.version}`, user.key.secret)).toEqual(first);
        expect((await expectJson<ModelVersion[]>(200, "GET", `${models}/versions`, user.client.secret)).map((version) => version.version)).toEqual([second.version]);
        expect((await callJson<ErrorResponse>("GET", `${models}/versions/${first.version}`, user.client.secret)).status).toBe(404);
        expect((await callJson<ErrorResponse>("PUT", `${models}/current`, user.key.secret, { version: first.version })).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/jobs`, user.client.secret, { kind: testPlugin.kinds[0], model: `my-model@${first.version}` })).body.error.code).toBe("invalid");

        const open = await postJob(user.pool.id, user.client.secret, { kind: testPlugin.kinds[0]!, model: "my-model" });
        expect((await callJson<ErrorResponse>("DELETE", models, user.key.secret)).body.error.code).toBe("conflict");
        await cancel(user, open);
        expect((await expectJson<{ name: string }>(200, "DELETE", models, user.key.secret)).name).toBe("my-model");
        expect((await callJson<ErrorResponse>("GET", models, user.client.secret)).status).toBe(404);
        expect((await getJob(user.pool.id, user.client.secret, open.id)).modelVersion).toBe(second.version);

        const again = await addModel(user.pool.id, user.key.secret, "my-model");
        expect(again.version).toBe(second.version + 1);
    });
});

describe("a board made before files were deleted", () => {
    it("names the files its jobs named, and counts its ended jobs from the update", async () => {
        const { user, clock, fake } = await poolWithStore();
        const input = await upload(user, "an input of an old job");
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [input.sha256] }] });
        const loot = await upload(user, "the loot of an old job");
        await runToEnd(user, job, [{ output: null, files: [loot.sha256], error: null }]);
        // As the board was before: no table of the files jobs name, no mark in its bucket, and the update comes ten days after the job ended.
        for (const mark of marks(fake)) fake.objects.delete(mark);
        const update = clock.time + 10 * day * 1000;
        await runInDurableObject(poolObject(user.pool.id), (_: PoolObject, state: DurableObjectState) => {
            state.storage.sql.exec("drop table job_files");
            state.storage.sql.exec("delete from storage_state");
            new SqliteBoardStore(state.storage.sql, update);
            const named = state.storage.sql.exec<{ sha256: string; role: string }>("select sha256, role from job_files where job_id = ? order by role", job.id).toArray();
            expect(named).toEqual([{ sha256: input.sha256, role: "input" }, { sha256: loot.sha256, role: "output" }]);
        });
        expect((await getJob(user.pool.id, user.client.secret, job.id)).keptUntil?.inputs).toBe(new Date(update + keepInputsDefaultSeconds * 1000).toISOString());

        // A new board marks its bucket again, and waits a day; then the old job's files stay until thirty days after the update.
        clock.advance(keepInputsDefaultSeconds + 1);
        await runAlarm(user.pool.id);
        clock.advance(day);
        await runAlarm(user.pool.id);
        expect([holds(fake, input.sha256), holds(fake, loot.sha256)]).toEqual([true, true]);
        clock.time = update + keepInputsDefaultSeconds * 1000 + 1;
        await runAlarm(user.pool.id);
        expect([holds(fake, input.sha256), holds(fake, loot.sha256)]).toEqual([false, false]);
    });
});
