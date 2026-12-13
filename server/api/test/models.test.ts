// A pool's models: versions by file hash, a name that points at one, and jobs resolved to a version when posted.

import type { ErrorResponse, Job, Model, ModelVersion } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addModel, adminKey, callJson, connectStore, expectJson, filesOf, getJob, joinPool, newUser, postJob, sha256Of, TestWorker, testPlugin, uploadTo, useManualClock } from "./helpers";

describe("models", () => {
    it("adds versions, points the name at the newest, and keeps the old ones", async () => {
        const user = await newUser();
        const models = `/pools/${user.pool.id}/models`;
        const first = await addModel(user.pool.id, user.client.secret, "my-image-model", { licence: "my-licence", defaults: { steps: 30 } });
        const second = await addModel(user.pool.id, user.key.secret, "my-image-model", { defaults: { steps: 20 } });
        expect([first.version, second.version]).toEqual([1, 2]);
        expect([first.keyId, second.keyId]).toEqual([user.client.id, user.key.id]);

        const model = await expectJson<Model>(200, "GET", `${models}/my-image-model`, user.key.secret);
        expect([model.current, model.versions]).toEqual([second, 2]);
        expect(await expectJson<ModelVersion[]>(200, "GET", `${models}/my-image-model/versions`, user.client.secret)).toEqual([second, first]);
        expect(await expectJson<ModelVersion>(200, "GET", `${models}/my-image-model/versions/1`, user.worker.secret)).toEqual(first);

        const back = await expectJson<Model>(200, "PUT", `${models}/my-image-model/current`, user.client.secret, { version: 1 });
        expect([back.current, back.versions]).toEqual([first, 2]);
        expect((await expectJson<Model[]>(200, "GET", models, user.key.secret)).map((listed) => [listed.name, listed.current.version])).toEqual([["my-image-model", 1]]);
    });

    it("changes nothing when the same version is added again, as an agent repeating itself would", async () => {
        const user = await newUser();
        const added = await addModel(user.pool.id, user.client.secret, "my-image-model");
        const again = await addModel(user.pool.id, user.key.secret, "my-image-model", {}, 200);
        expect(again).toEqual(added);
    });

    it("keeps each pool's models to itself", async () => {
        const first = await newUser("the first user");
        const second = await newUser("the second user");
        await addModel(first.pool.id, first.client.secret, "my-image-model");
        expect((await callJson<ErrorResponse>("GET", `/pools/${first.pool.id}/models/my-image-model`, second.key.secret)).status).toBe(404);
        expect(await expectJson<Model[]>(200, "GET", `/pools/${second.pool.id}/models`, second.key.secret)).toEqual([]);
        const posted = await callJson<ErrorResponse>("POST", `/pools/${second.pool.id}/jobs`, second.client.secret, { kind: "test.echo", model: "my-image-model" });
        expect([posted.status, posted.body.error.code]).toEqual([400, "invalid"]);
        // The same model listed in both is fine: only its description repeats, and its files are stored once.
        await addModel(second.pool.id, second.client.secret, "my-image-model");
    });

    it("needs a file with no url to be in the pool's store, which a pool without one can't have", async () => {
        const user = await newUser();
        const bytes = new TextEncoder().encode("the weights of a model of our own");
        const sha256 = await sha256Of(bytes);
        const file = { role: "weights", sha256, size: bytes.length };
        const add = () => callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/models/my-own-model/versions`, user.client.secret, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: [file] });
        const noStore = await add();
        expect([noStore.status, noStore.body.error.code]).toEqual([409, "noStore"]);
        await connectStore(user);
        const missing = await add();
        expect([missing.status, missing.body.error.code]).toEqual([400, "missingFiles"]);

        await uploadTo(user, bytes);
        const added = await addModel(user.pool.id, user.client.secret, "my-own-model", { files: [file] });
        expect(added.files).toEqual([{ ...file, url: null, path: null }]);
    });

    it("keeps each file's path in the version's folder, and hands it to the peon with the job", async () => {
        const user = await newUser();
        const files = [
            { role: "model", sha256: await sha256Of("a network"), size: 10, url: "https://models.example/my-network/onnx/model.onnx", path: "onnx/model.onnx" },
            { role: "data", sha256: await sha256Of("its weights"), size: 20, url: "https://models.example/my-network/onnx/model.onnx_data", path: "onnx/model.onnx_data" },
        ];
        const added = await addModel(user.pool.id, user.client.secret, "my-network", { files });
        expect(added.files).toEqual(files);
        expect(await addModel(user.pool.id, user.key.secret, "my-network", { files }, 200)).toEqual(added);

        await postJob(user.pool.id, user.client.secret, { kind: testPlugin.kinds[0]!, model: "my-network" });
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        expect((await worker.ready())!.model!.files).toEqual(files);
        worker.close();
    });

    it("gives the files of a version added without paths none, and finds it the same when it is added again so", async () => {
        const user = await newUser();
        const added = await addModel(user.pool.id, user.client.secret, "my-image-model");
        expect(added.files.map((file) => file.path)).toEqual([null]);
        expect(await addModel(user.pool.id, user.client.secret, "my-image-model", { files: added.files.map(({ path: _, ...file }) => file) }, 200)).toEqual(added);
        // Named now: another version.
        const named = await addModel(user.pool.id, user.client.secret, "my-image-model", { files: added.files.map((file) => ({ ...file, path: "weights.bin" })) });
        expect(named.version).toBe(added.version + 1);
    });

    it("refuses a path that leaves the version's folder or that Windows can't hold, two the same but for case, and a version naming only some of its files", async () => {
        const user = await newUser();
        const file = (path: string | null, tag: string) => ({ role: `role-${tag}`, sha256: "0".repeat(63) + tag, size: 1, url: "https://models.example/x", path });
        const refused: (string | null)[][] = [["../model.onnx"], ["onnx/../../model.onnx"], ["/model.onnx"], ["C:/model.onnx"], ["onnx\\model.onnx"], ["onnx//model.onnx"], ["onnx/"], ["model.onnx."], ["CON.onnx"], [""], ["model.onnx", "MODEL.onnx"], ["onnx", "onnx/model.onnx"], ["model.onnx", null]];
        for (const paths of refused) {
            const response = await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/models/my-network/versions`, user.client.secret, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: paths.map((path, index) => file(path, String(index))) });
            expect([paths, response.status, response.body.error.code]).toEqual([paths, 400, "invalid"]);
        }
        expect((await callJson<ErrorResponse>("GET", `/pools/${user.pool.id}/models/my-network`, user.key.secret)).status).toBe(404);
    });

    it("lets the owner's own keys and admins add models, but no peon's key, nor another account's keys", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow");
        await expectJson(200, "POST", `/pools/${owner.pool.id}/members`, owner.key.secret, { accountId: fellow.account.id });
        await joinPool(fellow, owner.pool.id, fellow.worker.id);
        const fellowsGiver = await expectJson<{ id: string; secret: string }>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's project", pool: owner.pool.id });
        for (const key of [owner.key.secret, owner.client.secret, adminKey]) await addModel(owner.pool.id, key, `model-${await sha256Of(key)}`.slice(0, 40));
        for (const key of [owner.worker.secret, fellow.key.secret, fellowsGiver.secret, fellow.worker.secret]) {
            const refused = await callJson<ErrorResponse>("POST", `/pools/${owner.pool.id}/models/my-image-model/versions`, key, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: [{ role: "weights", sha256: "0".repeat(64), size: 1, url: "https://models.example/x" }] });
            expect([refused.status, refused.body.error.code]).toEqual([403, "forbidden"]);
            expect((await callJson<Model[]>("GET", `/pools/${owner.pool.id}/models`, key)).status).toBe(200);
        }
        const pointing = await callJson<ErrorResponse>("PUT", `/pools/${owner.pool.id}/models/my-image-model/current`, owner.worker.secret, { version: 1 });
        expect(pointing.status).toBe(403);
    });

    it("refuses a name that wouldn't fit in a path, and a version with no files or kinds", async () => {
        const user = await newUser();
        for (const [name, changes] of [["has@sign", {}], [".hidden", {}], ["fine", { files: [] }], ["fine", { kinds: [] }]] as const) {
            const refused = await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/models/${encodeURIComponent(name)}/versions`, user.client.secret, { plugin: testPlugin.name, kinds: testPlugin.kinds, files: [{ role: "weights", sha256: "0".repeat(64), size: 1, url: "https://models.example/x" }], ...changes });
            expect([name, refused.status, refused.body.error.code]).toEqual([name, 400, "invalid"]);
        }
    });
});

describe("jobs with a model", () => {
    it("resolves the name to the version it points at when the job is posted, and keeps it", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const first = await addModel(user.pool.id, user.client.secret, "my-image-model", { requirements: { ramGb: 16, vramGb: 6 } });
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: first.name, requirements: { vramGb: 8 } });
        expect([posted.model, posted.modelVersion, posted.requirements]).toEqual([first.name, first.version, { ramGb: 16, vramGb: 8 }]);

        const second = await addModel(user.pool.id, user.client.secret, "my-image-model", { defaults: { steps: 4 } });
        const pinned = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: `${first.name}@${first.version}` });
        const latest = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: first.name });
        expect([pinned.modelVersion, latest.modelVersion]).toEqual([first.version, second.version]);

        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        expect([offer.id, offer.model?.version, offer.model?.files]).toEqual([posted.id, first.version, first.files]);
        expect((await getJob(user.pool.id, user.client.secret, posted.id)).modelVersion).toBe(first.version);
        worker.close();
    });

    it("refuses a model the pool lacks, a version it lacks, and a kind the model isn't for", async () => {
        const user = await newUser();
        const model = await addModel(user.pool.id, user.client.secret, "my-image-model");
        for (const job of [{ kind: "test.echo", model: "no-such-model" }, { kind: "test.echo", model: `${model.name}@9` }, { kind: "test.echo", model: `${model.name}@x` }, { kind: "image.edit", model: model.name }]) {
            const refused = await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/jobs`, user.client.secret, job);
            expect([job, refused.status, refused.body.error.code]).toEqual([job, 400, "invalid"]);
        }
    });

    it("prefers the worker whose cache holds the files, which it knows the model by", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const model = await addModel(user.pool.id, user.client.secret, "my-image-model");
        const other = await expectJson<{ id: string; secret: string }>(201, "POST", `/accounts/${user.account.id}/keys`, user.key.secret, { role: "worker", name: "a peon with the files", pools: [user.pool.id] });
        const without = await TestWorker.start(user.pool.id, user.worker.secret);
        const holding = await TestWorker.start(user.pool.id, other.secret, { filesOnDisk: filesOf(model) });
        expect([await without.ready(), await holding.ready()]).toEqual([null, null]);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", model: model.name });
        expect((posted as Job).worker).toBe(other.id);
        without.close();
        holding.close();
    });
});
