// A pool's models: versions by file hash, a name that points at one, and jobs resolved to a version when posted.

import type { ErrorResponse, Job, Model, ModelVersion, UploadResponse } from "@taiverns/shared";
import { exports } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { addModel, adminKey, callJson, expectJson, filesOf, getJob, newPatron, postJob, sha256Of, TestWorker, testPlugin, useManualClock } from "./helpers";

describe("models", () => {
    it("adds versions, points the name at the newest, and keeps the old ones", async () => {
        const patron = await newPatron();
        const models = `/pools/${patron.pool.id}/models`;
        const first = await addModel(patron.pool.id, patron.client.secret, "my-image-model", { licence: "my-licence", defaults: { steps: 30 } });
        const second = await addModel(patron.pool.id, patron.key.secret, "my-image-model", { defaults: { steps: 20 } });
        expect([first.version, second.version]).toEqual([1, 2]);
        expect([first.keyId, second.keyId]).toEqual([patron.client.id, patron.key.id]);

        const model = await expectJson<Model>(200, "GET", `${models}/my-image-model`, patron.key.secret);
        expect([model.current, model.versions]).toEqual([second, 2]);
        expect(await expectJson<ModelVersion[]>(200, "GET", `${models}/my-image-model/versions`, patron.client.secret)).toEqual([second, first]);
        expect(await expectJson<ModelVersion>(200, "GET", `${models}/my-image-model/versions/1`, patron.worker.secret)).toEqual(first);

        const back = await expectJson<Model>(200, "PUT", `${models}/my-image-model/current`, patron.client.secret, { version: 1 });
        expect([back.current, back.versions]).toEqual([first, 2]);
        expect((await expectJson<Model[]>(200, "GET", models, patron.key.secret)).map((listed) => [listed.name, listed.current.version])).toEqual([["my-image-model", 1]]);
    });

    it("changes nothing when the same version is added again, as an agent repeating itself would", async () => {
        const patron = await newPatron();
        const added = await addModel(patron.pool.id, patron.client.secret, "my-image-model");
        const again = await addModel(patron.pool.id, patron.key.secret, "my-image-model", {}, 200);
        expect(again).toEqual(added);
    });

    it("keeps each pool's models to itself", async () => {
        const first = await newPatron("the first patron");
        const second = await newPatron("the second patron");
        await addModel(first.pool.id, first.client.secret, "my-image-model");
        expect((await callJson<ErrorResponse>("GET", `/pools/${first.pool.id}/models/my-image-model`, second.key.secret)).status).toBe(404);
        expect(await expectJson<Model[]>(200, "GET", `/pools/${second.pool.id}/models`, second.key.secret)).toEqual([]);
        const posted = await callJson<ErrorResponse>("POST", `/pools/${second.pool.id}/jobs`, second.client.secret, { kind: "test.echo", model: "my-image-model" });
        expect([posted.status, posted.body.error.code]).toEqual([400, "invalid"]);
        // The same model listed in both is fine: only its description repeats, and its files are stored once.
        await addModel(second.pool.id, second.client.secret, "my-image-model");
    });

    it("needs a file with no url to be in the pool's file store", async () => {
        const patron = await newPatron();
        const bytes = new TextEncoder().encode("the weights of a model of our own");
        const sha256 = await sha256Of(bytes);
        const file = { role: "weights", sha256, size: bytes.length };
        const refused = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/models/my-own-model/versions`, patron.client.secret, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: [file] });
        expect([refused.status, refused.body.error.code]).toEqual([400, "missingFiles"]);

        const plan = (await expectJson<UploadResponse>(200, "POST", `/pools/${patron.pool.id}/files`, patron.worker.secret, { sha256, size: bytes.length })).upload!;
        const part = plan.parts[0]!;
        await exports.default.fetch(new Request(part.url, { method: part.method, headers: { ...part.headers, "Content-Length": String(bytes.length) }, body: bytes }));
        const added = await addModel(patron.pool.id, patron.client.secret, "my-own-model", { files: [file] });
        expect(added.files).toEqual([{ ...file, url: null }]);
    });

    it("lets the owner's own key, quest givers' keys and admins add models, but no peon's key nor another member's own key", async () => {
        const owner = await newPatron("the owner");
        const fellow = await newPatron("a fellow");
        await expectJson(200, "POST", `/pools/${owner.pool.id}/members`, owner.key.secret, { accountId: fellow.account.id });
        const fellowsGiver = await expectJson<{ id: string; secret: string }>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's project", pool: owner.pool.id });
        for (const key of [owner.key.secret, owner.client.secret, fellowsGiver.secret, adminKey]) await addModel(owner.pool.id, key, `model-${await sha256Of(key)}`.slice(0, 40));
        for (const key of [owner.worker.secret, fellow.key.secret, fellow.worker.secret]) {
            const refused = await callJson<ErrorResponse>("POST", `/pools/${owner.pool.id}/models/my-image-model/versions`, key, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: [{ role: "weights", sha256: "0".repeat(64), size: 1, url: "https://models.example/x" }] });
            expect([refused.status, refused.body.error.code]).toEqual([403, "forbidden"]);
            expect((await callJson<Model[]>("GET", `/pools/${owner.pool.id}/models`, key)).status).toBe(200);
        }
        const pointing = await callJson<ErrorResponse>("PUT", `/pools/${owner.pool.id}/models/my-image-model/current`, owner.worker.secret, { version: 1 });
        expect(pointing.status).toBe(403);
    });

    it("refuses a name that wouldn't fit in a path, and a version with no files or kinds", async () => {
        const patron = await newPatron();
        for (const [name, changes] of [["has@sign", {}], [".hidden", {}], ["fine", { files: [] }], ["fine", { kinds: [] }]] as const) {
            const refused = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/models/${encodeURIComponent(name)}/versions`, patron.client.secret, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: [{ role: "weights", sha256: "0".repeat(64), size: 1, url: "https://models.example/x" }], ...changes });
            expect([name, refused.status, refused.body.error.code]).toEqual([name, 400, "invalid"]);
        }
    });
});

describe("jobs with a model", () => {
    it("resolves the name to the version it points at when the job is posted, and keeps it", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const first = await addModel(patron.pool.id, patron.client.secret, "my-image-model", { requirements: { ramGb: 16, vramGb: 6 } });
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", model: first.name, requirements: { vramGb: 8 } });
        expect([posted.model, posted.modelVersion, posted.requirements]).toEqual([first.name, first.version, { ramGb: 16, vramGb: 8 }]);

        const second = await addModel(patron.pool.id, patron.client.secret, "my-image-model", { defaults: { steps: 4 } });
        const pinned = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", model: `${first.name}@${first.version}` });
        const latest = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", model: first.name });
        expect([pinned.modelVersion, latest.modelVersion]).toEqual([first.version, second.version]);

        const worker = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const offer = (await worker.ready())!;
        expect([offer.id, offer.model?.version, offer.model?.files]).toEqual([posted.id, first.version, first.files]);
        expect((await getJob(patron.pool.id, patron.client.secret, posted.id)).modelVersion).toBe(first.version);
        worker.close();
    });

    it("refuses a model the pool lacks, a version it lacks, and a kind the model isn't for", async () => {
        const patron = await newPatron();
        const model = await addModel(patron.pool.id, patron.client.secret, "my-image-model");
        for (const job of [{ kind: "test.echo", model: "no-such-model" }, { kind: "test.echo", model: `${model.name}@9` }, { kind: "test.echo", model: `${model.name}@x` }, { kind: "image.edit", model: model.name }]) {
            const refused = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs`, patron.client.secret, job);
            expect([job, refused.status, refused.body.error.code]).toEqual([job, 400, "invalid"]);
        }
    });

    it("prefers the worker whose cache holds the files, which it knows the model by", async () => {
        const patron = await newPatron();
        await useManualClock(patron.pool.id);
        const model = await addModel(patron.pool.id, patron.client.secret, "my-image-model");
        const other = await expectJson<{ id: string; secret: string }>(201, "POST", `/accounts/${patron.account.id}/keys`, patron.key.secret, { role: "worker", name: "a peon with the files" });
        const without = await TestWorker.start(patron.pool.id, patron.worker.secret);
        const holding = await TestWorker.start(patron.pool.id, other.secret, { filesOnDisk: filesOf(model) });
        expect([await without.ready(), await holding.ready()]).toEqual([null, null]);
        const posted = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo", model: model.name });
        expect((posted as Job).worker).toBe(other.id);
        without.close();
        holding.close();
    });
});
