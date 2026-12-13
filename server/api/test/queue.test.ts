// What a peon reads of its pool's queue: what each queued job needs and why it waits, so that it can say what it lacks
// to take them (CONTEXT.md, decision 48).

import type { ErrorResponse, QueueView } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addMember, addModel, callJson, document, expectJson, joinPool, machine, newUser, postJob, TestWorker } from "./helpers";

const queue = (poolId: string, key: string) => expectJson<QueueView>(200, "GET", `/pools/${poolId}/queue`, key);

describe("the queue, for a pool's peons", () => {
    it("tells a peon what each queued job needs, in line order, with the model versions they run with", async () => {
        const user = await newUser();
        const version = await addModel(user.pool.id, user.key.secret, "a-model");
        const later = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: "a-model" });
        const first = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", priority: { class: "interactive", value: 0 }, requirements: { vramGb: 4 } });

        const view = await queue(user.pool.id, user.worker.secret);

        expect(view.count).toBe(2);
        expect(view.jobs.map((job) => [job.id, job.kind, job.model, job.requirements, job.waiting])).toEqual([
            [first.id, first.kind, null, first.requirements, { reason: "noWorkers", position: 1 }],
            [later.id, later.kind, { name: version.name, version: version.version }, later.requirements, { reason: "noWorkers", position: 2 }],
        ]);
        expect(view.models).toEqual([version]);
    });

    it("gives no job's todos or quest giver", async () => {
        const user = await newUser();
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: await document({ secret: "the input" }), files: [] }] });

        const [job] = (await queue(user.pool.id, user.worker.secret)).jobs;

        for (const field of ["todos", "accountId", "keyId"]) expect(job).not.toHaveProperty(field);
    });

    it("says why each job waits, by the peons connected", async () => {
        const user = await newUser();
        const runnable = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const otherKind = await postJob(user.pool.id, user.client.secret, { kind: "image.edit" });
        const tooBig = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", requirements: { vramGb: machine.gpus[0]!.vramTotalGb + 1 } });
        const peon = await TestWorker.start(user.pool.id, user.worker.secret);

        const view = await queue(user.pool.id, user.worker.secret);

        expect(Object.fromEntries(view.jobs.map((job) => [job.id, job.waiting.reason]))).toEqual({ [runnable.id]: "busy", [otherKind.id]: "noPlugin", [tooBig.id]: "requirements" });
        peon.close();
    });

    it("is read with a worker key or an account key of the pool, not a quest giver's, nor from outside the pool", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        const stranger = await newUser("a stranger");
        await addMember(owner, owner.pool.id, fellow);
        await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" });
        // A member's peon reads it once its key has joined the pool.
        expect((await callJson<ErrorResponse>("GET", `/pools/${owner.pool.id}/queue`, fellow.worker.secret)).status).toBe(404);
        await joinPool(fellow, owner.pool.id, fellow.worker.id);

        for (const key of [owner.worker.secret, owner.key.secret, fellow.worker.secret]) expect((await queue(owner.pool.id, key)).count).toBe(1);
        expect((await callJson<ErrorResponse>("GET", `/pools/${owner.pool.id}/queue`, owner.client.secret)).status).toBe(403);
        expect((await callJson<ErrorResponse>("GET", `/pools/${owner.pool.id}/queue`, stranger.worker.secret)).status).toBe(404);
    });
});
