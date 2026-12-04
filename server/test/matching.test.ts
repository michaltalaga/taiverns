// The innkeeper: which jobs a worker can take, and which it gets first.

import { describe, expect, it } from "vitest";
import { assign } from "../src/scheduler";
import type { JobRow, WorkerRow } from "../src/board-store";
import { done, getJob, machine, newKey, newPatron, postJob, TestWorker, useManualClock } from "./helpers";

describe("matching, through the server", () => {
    it("offers jobs for the loaded model first, then one on disk, then one to download, with interactive ones before all", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const kinds = { kind: "test.echo" };
        const toDownload = await postJob(patron.pool.id, patron.client.secret, { ...kinds, model: "model-to-download" });
        const onDisk = await postJob(patron.pool.id, patron.client.secret, { ...kinds, model: "model-on-disk" });
        const loaded = await postJob(patron.pool.id, patron.client.secret, { ...kinds, model: "model-loaded" });
        const interactive = await postJob(patron.pool.id, patron.client.secret, { ...kinds, model: "model-to-download", priority: { class: "interactive", value: 0 } });

        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret, { loadedModel: "model-loaded", modelsOnDisk: ["model-on-disk"] });
        const order: string[] = [];
        for (;;) {
            const offer = await worker.ready();
            if (offer === null) break;
            order.push(offer.id);
            await done(patron.pool.id, patron.worker.secret, offer);
        }
        expect(order).toEqual([interactive.id, loaded.id, onDisk.id, toDownload.id]);
        worker.close();
    });

    it("offers a job only to a worker with a plugin for its kind and a machine that meets its requirements", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const tooBig = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", requirements: { vramGb: 24 } });
        const otherKind = await postJob(patron.pool.id, patron.client.secret, { kind: "image.edit" });
        const otherBackend = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", requirements: { gpu: ["metal"] } });
        const fits = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", requirements: { gpu: ["vulkan"], vramGb: 8, ramGb: 32 } });

        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = (await worker.ready())!;
        expect(offer.id).toBe(fits.id);
        await done(patron.pool.id, patron.worker.secret, offer);
        expect(await worker.ready()).toBeNull();
        const states = await Promise.all([tooBig, otherKind, otherBackend].map(async (job) => (await getJob(patron.pool.id, patron.client.secret, job.id)).state));
        expect(states).toEqual(["queued", "queued", "queued"]);
        worker.close();
    });

    it("sends a new job to the free worker that has its model loaded", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const second = await newKey(patron.account.id, "worker", "a second peon");
        const withoutModel = await TestWorker.start(patron.pool.id, patron.worker.secret);
        expect(await withoutModel.ready()).toBeNull();
        const withModel = await TestWorker.start(patron.pool.id, second.secret, { loadedModel: "my-image-model" });
        expect(await withModel.ready()).toBeNull();

        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", model: "my-image-model" });
        expect(posted.worker).toBe(second.id);
        expect((await withModel.expect("offer")).job.id).toBe(posted.id);
        expect(withoutModel.unread).toEqual([]);
        withoutModel.close();
        withModel.close();
    });
});

describe("assign", () => {
    const worker = (id: string, loadedModel: string | null = null): WorkerRow => ({ id, accountId: "an account", connectionId: `connection of ${id}`, version: "0.1.0", plugins: [{ name: "test", kinds: ["test.echo"] }], machine, loadedModel, modelsOnDisk: [], readySince: 0, lastSeenAt: 0 });
    const job = (id: string, seq: number, changes: Partial<JobRow> = {}): JobRow => ({
        id, seq, poolId: "a pool", accountId: "an account", keyId: "a key", kind: "test.echo", input: null, files: [], model: null, requirements: {}, priority: { class: "batch", value: 0 }, timeoutSeconds: null, maxAttempts: 3, idempotencyKey: null,
        state: "queued", attempts: 0, workerId: null, leaseExpiresAt: null, deadlineAt: null, progress: null, result: null, error: null, createdAt: 0, updatedAt: 0, endedAt: null, ...changes,
    });
    const pairs = (offers: ReturnType<typeof assign>) => offers.map((offer) => [offer.worker.id, offer.job.id]);

    it("takes a higher priority value first, then the job posted first", () => {
        const jobs = [job("low", 1, { priority: { class: "batch", value: -1 } }), job("early", 2), job("late", 3), job("high", 4, { priority: { class: "batch", value: 5 } })];
        expect(pairs(assign([worker("a")], jobs))).toEqual([["a", "high"]]);
        expect(pairs(assign([worker("a"), worker("b"), worker("c")], jobs))).toEqual([["a", "high"], ["b", "early"], ["c", "late"]]);
    });

    it("gives each job to the worker with its model, whichever has waited longer", () => {
        const jobs = [job("for x", 1, { model: "x" }), job("for y", 2, { model: "y" })];
        expect(pairs(assign([worker("has y", "y"), worker("has x", "x")], jobs))).toEqual([["has x", "for x"], ["has y", "for y"]]);
    });

    it("leaves out workers that haven't registered", () => {
        expect(assign([{ ...worker("a"), plugins: null }], [job("j", 1)])).toEqual([]);
    });
});
