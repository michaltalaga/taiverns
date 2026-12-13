// The client's models against the real server: added from local files (in parts when big) or from a hub's metadata,
// with versions, and jobs that run with them (DESIGN.md, "Models"; CONTEXT.md, decision 30: agents add models).

import { createHash } from "node:crypto";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { TaivernsError } from "../../src/api";
import { TaivernsClient } from "../../src/client";
import { HuggingFace } from "../../src/hugging-face";
import { closeClients, type Peon, newPool, serverUrl, testKind, testPlugin } from "./harness";
import { singleUploadMaxBytes } from "./server";

let folder: string;
const peons: Peon[] = [];

beforeAll(async () => {
    folder = await mkdtemp(join(tmpdir(), "taiverns-npm-models-"));
});

afterAll(async () => {
    await rm(folder, { recursive: true, force: true });
});

afterEach(() => {
    for (const peon of peons.splice(0)) peon.stop();
    closeClients();
});

/** A fake model file of made-up bytes, different for each name, on disk. */
async function fakeFile(name: string, size: number): Promise<{ path: string; sha256: string }> {
    const bytes = new Uint8Array(size);
    const seed = new TextEncoder().encode(name);
    for (let index = 0; index < size; index++) bytes[index] = (seed[index % seed.length]! + (index >> 12)) & 0xff;
    const path = join(folder, name);
    await writeFile(path, bytes);
    return { path, sha256: createHash("sha256").update(bytes).digest("hex") };
}

const forTestPlugin = { plugin: testPlugin.name, kinds: [testKind] };

describe("a model of local files", () => {
    it("goes up, in parts when big, and a job runs with its files", async () => {
        const { user, pool, client } = await newPool("a model of our own", { store: true });
        const big = await fakeFile("diffusion weights", singleUploadMaxBytes + 1024 * 1024);
        const small = await fakeFile("vae weights", 4096);
        const heard: string[] = [];

        const added = await client.addLocalModel("my-image-model", { diffusion: big.path, vae: small.path }, forTestPlugin, { log: (line) => heard.push(line) });
        peons.push(await user.startPeon(pool));
        const job = await client.post(testKind, { steps: 1 }, { model: added.name });
        await job.result();
        const downloaded = join(folder, "downloaded");
        await client.download(big.sha256, downloaded);

        expect(added.files.map(({ role, sha256, size, url, path }) => ({ role, sha256, size, url, path }))).toEqual([
            { role: "diffusion", sha256: big.sha256, size: singleUploadMaxBytes + 1024 * 1024, url: null, path: "diffusion weights" },
            { role: "vae", sha256: small.sha256, size: 4096, url: null, path: "vae weights" },
        ]);
        expect(job.job.modelVersion).toBe(added.version);
        expect(job.job.attempts[0]?.record?.model?.files).toEqual([big.sha256, small.sha256]);
        expect(createHash("sha256").update(await readFile(downloaded)).digest("hex")).toBe(big.sha256);
        expect(heard.length).toBeGreaterThan(0);
    });

    it("keeps the paths it is given, and leaves bytes with no name, given none, without paths, as versions were before", async () => {
        const { client } = await newPool("named files", { store: true });
        const network = await fakeFile("network", 2048);
        const weights = await fakeFile("weights", 4096);

        const named = await client.addLocalModel("my-network", { model: { file: network.path, path: "onnx/model.onnx" }, data: weights.path }, forTestPlugin);
        const unnamed = await client.addLocalModel("my-bytes", { model: await readFile(network.path), data: { file: weights.path } }, forTestPlugin);

        expect(named.files.map((file) => file.path)).toEqual(["onnx/model.onnx", "weights"]);
        expect(unnamed.files.map((file) => file.path)).toEqual([null, null]);
    });

    it("isn't added with a peon's key, which only runs what it is given", async () => {
        const { user, pool } = await newPool("no models from peons", { store: true });
        const peonsKey = new TaivernsClient(serverUrl, pool, await user.newKey("worker", "a peon that may not add models", pool));
        const small = await fakeFile("weights a peon has", 1024);

        const refused = await peonsKey.addLocalModel("my-image-model", { weights: small.path }, forTestPlugin).catch((error: unknown) => error);

        expect(refused).toBeInstanceOf(TaivernsError);
        expect((refused as TaivernsError).status).toBe(403);
    });
});

describe("versions", () => {
    it("move the name, can be named in a job, and the name can be pointed back", async () => {
        const { client } = await newPool("versions", { store: true });
        const first = await client.addLocalModel("my-image-model", { weights: (await fakeFile("first weights", 2048)).path }, forTestPlugin);
        const second = await client.addLocalModel("my-image-model", { weights: (await fakeFile("second weights", 2048)).path }, forTestPlugin);

        const latest = await client.post(testKind, {}, { model: "my-image-model" });
        const pinned = await client.post(testKind, {}, { model: `my-image-model@${first.version}` });
        const pointedBack = await client.setCurrentModelVersion("my-image-model", first.version);
        const back = await client.post(testKind, {}, { model: "my-image-model" });

        expect([latest, pinned, back].map((job) => job.job.modelVersion)).toEqual([second.version, first.version, first.version]);
        expect(pointedBack.current.version).toBe(first.version);
        expect((await client.listModelVersions("my-image-model")).map((version) => version.version)).toEqual([second.version, first.version]);
        expect((await client.getModelVersion("my-image-model", second.version)).files).toEqual(second.files);
        expect(await client.getModel("my-image-model")).toMatchObject({ name: "my-image-model", versions: 2, current: { version: first.version } });
        expect((await client.listModels()).map((model) => model.name)).toEqual(["my-image-model"]);
    });

    it("added again as they are change nothing, so that an agent can repeat itself", async () => {
        const { client } = await newPool("repeated", { store: true });
        const weights = await fakeFile("the same weights", 2048);

        const first = await client.addLocalModel("my-image-model", { weights: weights.path }, forTestPlugin);
        const again = await client.addLocalModel("my-image-model", { weights: weights.path }, forTestPlugin);

        expect(again.version).toBe(first.version);
        expect((await client.getModel("my-image-model")).versions).toBe(1);
    });
});

describe("a model on a hub", () => {
    it("is added from its metadata, its files pinned to the commit, with the hub's licence", async () => {
        const { client } = await newPool("a hub's model");
        const repo = "my-org/my-image-model";
        const commit = "c".repeat(40);
        const weights = createHash("sha256").update("the weights on the hub").digest("hex");
        const metadata = { sha: commit, cardData: { license: "my-licence" }, siblings: [{ rfilename: "model.safetensors", size: 134, lfs: { sha256: weights, size: 123_456 } }] };
        const hub = new HuggingFace({ hub: "http://hub.test/", fetch: async () => Response.json(metadata) });

        const added = await client.addHuggingFaceModel("my-image-model", repo, { diffusion: "model.safetensors" }, forTestPlugin, { hub });

        expect(added).toMatchObject({ licence: metadata.cardData.license, source: `huggingface:${repo}@${commit}` });
        expect(added.files).toEqual([{ role: "diffusion", sha256: weights, size: 123_456, url: hub.fileUrl({ repo, commit, licence: null, files: [] }, "model.safetensors").toString(), path: "model.safetensors" }]);
    });
});
