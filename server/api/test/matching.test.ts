// The innkeeper: which jobs a worker can take, and which it gets first.

import { describe, expect, it } from "vitest";
import { assign } from "../src/scheduler";
import type { JobRow, ModelVersionRow, WorkerRow } from "../src/board-store";
import { compareVersions } from "../src/models";
import { addModel, done, filesOf, getJob, machine, newKey, newUser, postJob, TestWorker, testPlugin, useManualClock } from "./helpers";

describe("matching, through the server", () => {
    it("offers jobs for the loaded model first, then one on disk, then one to download, with interactive ones before all", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const kinds = { kind: "test.echo" };
        const [modelToDownload, modelOnDisk, modelLoaded] = await Promise.all(["model-to-download", "model-on-disk", "model-loaded"].map((name) => addModel(user.pool.id, user.key.secret, name)));
        const toDownload = await postJob(user.pool.id, user.client.secret, { ...kinds, model: modelToDownload!.name });
        const onDisk = await postJob(user.pool.id, user.client.secret, { ...kinds, model: modelOnDisk!.name });
        const loaded = await postJob(user.pool.id, user.client.secret, { ...kinds, model: modelLoaded!.name });
        const interactive = await postJob(user.pool.id, user.client.secret, { ...kinds, model: modelToDownload!.name, priority: { class: "interactive", value: 0 } });

        const worker = await TestWorker.start(user.pool.id, user.worker.secret, { loadedFiles: filesOf(modelLoaded!), filesOnDisk: [...filesOf(modelLoaded!), ...filesOf(modelOnDisk!)] });
        const order: string[] = [];
        for (;;) {
            const offer = await worker.ready();
            if (offer === null) break;
            order.push(offer.id);
            await done(user.pool.id, user.worker.secret, offer);
        }
        expect(order).toEqual([interactive.id, loaded.id, onDisk.id, toDownload.id]);
        worker.close();
    });

    it("offers a job only to a worker with a plugin for its kind and a machine that meets its requirements", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const tooBig = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", requirements: { vramGb: 24 } });
        const otherKind = await postJob(user.pool.id, user.client.secret, { kind: "image.edit" });
        const otherBackend = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", requirements: { gpu: ["metal"] } });
        const fits = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", requirements: { gpu: ["vulkan"], vramGb: 8, ramGb: 32 } });

        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        expect(offer.id).toBe(fits.id);
        await done(user.pool.id, user.worker.secret, offer);
        expect(await worker.ready()).toBeNull();
        const states = await Promise.all([tooBig, otherKind, otherBackend].map(async (job) => (await getJob(user.pool.id, user.client.secret, job.id)).state));
        expect(states).toEqual(["queued", "queued", "queued"]);
        worker.close();
    });

    it("sends a new job to the free worker that has its model loaded", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const second = await newKey(user.account.id, "worker", "a second peon", user.pool.id);
        const withoutModel = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await withoutModel.ready()).toBeNull();
        const model = await addModel(user.pool.id, user.client.secret, "my-image-model");
        const withModel = await TestWorker.start(user.pool.id, second.secret, { loadedFiles: filesOf(model) });
        expect(await withModel.ready()).toBeNull();

        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name });
        expect(posted.worker).toBe(second.id);
        expect((await withModel.expect("offer")).job.id).toBe(posted.id);
        expect(withoutModel.unread).toEqual([]);
        withoutModel.close();
        withModel.close();
    });

    it("offers a job only to a worker with the plugin its model version names, at that version or newer", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const [older, newer] = await Promise.all([newKey(user.account.id, "worker", "a peon with an older plugin", user.pool.id), newKey(user.account.id, "worker", "a peon with a newer plugin", user.pool.id)]);
        const model = await addModel(user.pool.id, user.client.secret, "my-image-model", { pluginVersion: "1.10" });
        const withOther = await TestWorker.start(user.pool.id, user.worker.secret, { plugins: [{ ...testPlugin, name: "another-plugin" }] });
        const withOlder = await TestWorker.start(user.pool.id, older.secret, { plugins: [{ ...testPlugin, version: "1.9.5" }] });
        expect([await withOther.ready(), await withOlder.ready()]).toEqual([null, null]);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name });
        expect((await getJob(user.pool.id, user.client.secret, posted.id)).waiting?.reason).toBe("noPlugin");

        const withNewer = await TestWorker.start(user.pool.id, newer.secret, { plugins: [{ ...testPlugin, version: "1.10.1" }] });
        const offer = (await withNewer.ready())!;
        expect([offer.id, offer.model]).toEqual([posted.id, { name: model.name, version: model.version, plugin: model.plugin, pluginVersion: model.pluginVersion, files: model.files, defaults: model.defaults }]);
        for (const worker of [withOther, withOlder, withNewer]) worker.close();
    });

    it("keeps a job whose model a worker would have to download from a worker that downloads none, which says why it waits as for a busy one", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const model = await addModel(user.pool.id, user.client.secret, "my-image-model");
        const worker = await TestWorker.start(user.pool.id, user.worker.secret, { downloadsModels: false });
        expect(await worker.ready()).toBeNull();
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name });
        expect(worker.unread).toEqual([]);
        expect((await getJob(user.pool.id, user.client.secret, posted.id)).waiting?.reason).toBe("busy");

        // Once the model is fetched ahead, the worker says its files again, and gets the job.
        await worker.register({ filesOnDisk: filesOf(model), downloadsModels: false });
        expect((await worker.ready())?.id).toBe(posted.id);
        expect(worker.unread).toEqual([]);
        worker.close();
    });
});

describe("compareVersions", () => {
    it("compares dotted versions part by part, as numbers", () => {
        expect([compareVersions("1.10", "1.9"), compareVersions("1.2", "1.2.0"), compareVersions("0.9", "1.0"), compareVersions("2.0.0", "2.0.0")]).toEqual([1, 0, -1, 0]);
    });
});

describe("assign", () => {
    const version = (name: string): ModelVersionRow => ({ name, version: 1, plugin: testPlugin.name, pluginVersion: null, kinds: testPlugin.kinds, files: [{ role: "weights", sha256: name.repeat(64).slice(0, 64), size: 1, url: null, path: null }], requirements: {}, licence: null, defaults: null, source: null, accountId: null, keyId: null, createdAt: 0 });
    const worker = (id: string, loaded: ModelVersionRow | null = null): WorkerRow => ({
        id,
        accountId: "an account",
        connectionId: `connection of ${id}`,
        version: "0.1.0",
        plugins: [testPlugin],
        machine,
        loadedFiles: loaded?.files.map((file) => file.sha256) ?? [],
        filesOnDisk: [],
        cache: null,
        downloadsModels: true,
        servesPage: false,
        readySince: 0,
        lastSeenAt: 0,
    });
    const job = (id: string, seq: number, changes: Partial<JobRow> = {}): JobRow => ({
        id,
        seq,
        poolId: "a pool",
        accountId: "an account",
        keyId: "a key",
        kind: "test.echo",
        todos: [{ input: null, files: [] }],
        model: null,
        modelVersion: null,
        requirements: {},
        priority: { class: "batch", value: 0 },
        timeoutSeconds: null,
        maxAttempts: 3,
        idempotencyKey: null,
        tags: [],
        clientAwaySeconds: null,
        clientAwayEndsAt: null,
        state: "queued",
        attempts: 0,
        workerId: null,
        lastWorkerId: null,
        startedAt: null,
        leaseExpiresAt: null,
        deadlineAt: null,
        progress: null,
        result: null,
        error: null,
        createdAt: 0,
        updatedAt: 0,
        endedAt: null,
        deletedAt: null,
        ...changes,
    });
    const pairs = (offers: ReturnType<typeof assign>) => offers.map((offer) => [offer.worker.id, offer.job.id]);

    it("takes a higher priority value first, then the job posted first", () => {
        const jobs = [job("low", 1, { priority: { class: "batch", value: -1 } }), job("early", 2), job("late", 3), job("high", 4, { priority: { class: "batch", value: 5 } })];
        expect(pairs(assign([worker("a")], jobs))).toEqual([["a", "high"]]);
        expect(pairs(assign([worker("a"), worker("b"), worker("c")], jobs))).toEqual([["a", "high"], ["b", "early"], ["c", "late"]]);
    });

    it("gives each job to the worker with its model, whichever has waited longer", () => {
        const [x, y] = [version("a"), version("b")];
        const jobs = [job("for x", 1, { model: x.name, modelVersion: x }), job("for y", 2, { model: y.name, modelVersion: y })];
        expect(pairs(assign([worker("has y", y), worker("has x", x)], jobs))).toEqual([["has x", "for x"], ["has y", "for y"]]);
    });

    it("gives a worker that downloads no model only the jobs whose model files it has", () => {
        const [x, y] = [version("a"), version("b")];
        const [forX, forY, withNone] = [job("for x", 1, { model: x.name, modelVersion: x }), job("for y", 2, { model: y.name, modelVersion: y }), job("with none", 3)];
        const asked = { ...worker("asked"), downloadsModels: false, filesOnDisk: x.files.map((file) => file.sha256) };
        expect(pairs(assign([asked], [forY, forX]))).toEqual([["asked", "for x"]]);
        expect(pairs(assign([asked], [forY]))).toEqual([]);
        expect(pairs(assign([asked], [forY, withNone]))).toEqual([["asked", "with none"]]);
        expect(pairs(assign([{ ...asked, downloadsModels: true }], [forY]))).toEqual([["asked", "for y"]]);
    });

    it("leaves out workers that haven't registered", () => {
        expect(assign([{ ...worker("a"), plugins: null }], [job("j", 1)])).toEqual([]);
    });
});
