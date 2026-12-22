// The models a tAIvern's peons already hold, from the user's other tAIverns, offered to it: which versions, from where,
// on which peons, and which "add all" adds; and reading the other tAIverns with no more calls than that needs. The tests
// compare with the versions, peons and tAIverns they put in, never with words the code writes.

import type { BoardView, Model, ModelFile, ModelRef, ModelVersion, Pool, Sha256, WorkerStatus } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addable, addedWithAll, copyRequest, heldBy, type Offer, offers, type OtherPool, type Reader, readOthers } from "../src/peon-models";

const sha = (seed: number) => seed.toString(16).padStart(64, "0");
const at = new Date(0).toISOString();

function file(seed: number, url: string | null = `https://hub.example/${seed}.safetensors`): ModelFile {
    return { role: `role-${seed}`, sha256: sha(seed), size: seed * 1000, url, path: null };
}

function version(name: string, number: number, files: ModelFile[], changes: Partial<ModelVersion> = {}): ModelVersion {
    return { name, version: number, plugin: "my-plugin", pluginVersion: "1.2", kinds: ["image.generate"], files, requirements: { vramGb: 8 }, licence: "my-licence", defaults: { steps: 30 }, source: `my-source/${name}`, accountId: "my-account", keyId: null, createdAt: at, ...changes };
}

const model = (current: ModelVersion, versions = current.version): Model => ({ name: current.name, current, versions, createdAt: at, updatedAt: at });

function worker(id: string, changes: Partial<WorkerStatus> = {}): WorkerStatus {
    return { id, accountId: "my-account", activity: "idle", version: null, plugins: null, machine: null, loadedModel: null, modelsOnDisk: [], filesOnDisk: 0, cache: null, job: null, readySince: null, lastSeenAt: at, servesPage: true, stats: { succeeded: 0, failed: 0, lost: 0, averageMs: null }, ...changes };
}

const pool = (id: string): Pool => ({ id, name: `${id}-name`, ownerAccountId: "my-account", public: false, createdAt: at });
const ref = (version: ModelVersion): ModelRef => ({ name: version.name, version: version.version });

/** Another tAIvern whose board shows `peons`, holding what each holds there. */
function other(id: string, peons: WorkerStatus[], models: Model[], older: ModelVersion[] = []): OtherPool {
    return { pool: pool(id), workers: peons, models, older };
}

const versionsOf = (list: Offer[]) => list.map((offer) => offer.version);

describe("models the peons already hold", () => {
    const image = version("my-image-model", 3, [file(1), file(2)]);
    const embed = version("my-embed-model", 1, [file(3)]);
    const peon = worker("my-peon");

    it("offers what this tAIvern's peons hold in another tAIvern and it lacks, with the peons that hold it, loaded or in their cache", () => {
        const second = worker("my-other-peon");
        const stranger = worker("not-this-tAIverns-peon");
        const there = other("elsewhere", [worker(peon.id, { modelsOnDisk: [ref(image)] }), worker(second.id, { loadedModel: ref(image) }), worker(stranger.id, { modelsOnDisk: [ref(embed)] })], [model(image), model(embed)]);
        const list = offers({ models: [], workers: [peon, second] }, [there], new Set());
        expect(versionsOf(list)).toEqual([image]);
        expect(list[0]!.peons).toEqual([peon, second]);
        expect(list[0]!.from).toEqual([{ pool: there.pool, version: image.version }]);
        expect(list.every(addedWithAll)).toBe(true);
    });

    it("offers nothing this tAIvern has already, by its plugin and files, under any name", () => {
        const there = other("elsewhere", [worker(peon.id, { modelsOnDisk: [ref(image), ref(embed)] })], [model(image), model(embed)]);
        const here = [model(version("my-own-name", 1, [...image.files].reverse(), { defaults: null }))];
        expect(versionsOf(offers({ models: here, workers: [peon] }, [there], new Set()))).toEqual([embed]);
        const otherPlugin = [model(version("my-own-name", 1, image.files, { plugin: "my-other-plugin" }))];
        expect(versionsOf(offers({ models: otherPlugin, workers: [peon] }, [there], new Set()))).toEqual([embed, image]);
    });

    it("offers a model's current version where a peon holds it, else the newest it holds", () => {
        const first = version(image.name, 1, [file(4)]);
        const second = version(image.name, 2, [file(5)]);
        const held = (refs: ModelRef[]) => offers({ models: [], workers: [peon] }, [other("elsewhere", [worker(peon.id, { modelsOnDisk: refs })], [model(image)], [first, second])], new Set());
        expect(versionsOf(held([ref(first), ref(image), ref(second)]))).toEqual([image]);
        expect(versionsOf(held([ref(first), ref(second)]))).toEqual([second]);
    });

    it("offers once a version two tAIverns have alike, from both", () => {
        const same = version(image.name, 7, image.files);
        const one = other("one", [worker(peon.id, { modelsOnDisk: [ref(image)] })], [model(image)]);
        const two = other("two", [worker(peon.id, { modelsOnDisk: [ref(same)] })], [model(same)]);
        const list = offers({ models: [], workers: [peon] }, [one, two], new Set());
        expect(list.map((offer) => offer.from)).toEqual([[{ pool: one.pool, version: image.version }, { pool: two.pool, version: same.version }]]);
        expect(list.every(addedWithAll)).toBe(true);
    });

    it("leaves out of adding all two versions of one name from two tAIverns, each still added alone", () => {
        const rival = version(image.name, 1, [file(6)]);
        const one = other("one", [worker(peon.id, { modelsOnDisk: [ref(image)] })], [model(image)]);
        const two = other("two", [worker(peon.id, { modelsOnDisk: [ref(rival)] })], [model(rival)]);
        const list = offers({ models: [], workers: [peon] }, [one, two], new Set());
        expect(versionsOf(list)).toEqual([image, rival]);
        expect(list.map(addable)).toEqual([true, true]);
        expect(list.filter(addedWithAll)).toEqual([]);
    });

    it("leaves out of adding all a model whose name here points at other files, which adding moves", () => {
        const mine = model(version(image.name, 2, [file(7)]));
        const list = offers({ models: [mine], workers: [peon] }, [other("elsewhere", [worker(peon.id, { modelsOnDisk: [ref(image)] })], [model(image)])], new Set());
        expect(list.map((offer) => offer.replaces)).toEqual([mine]);
        expect(list.map(addable)).toEqual([true]);
        expect(list.filter(addedWithAll)).toEqual([]);
    });

    it("can't add a model whose files with no URL this tAIvern's store doesn't hold, and can once it holds them", () => {
        const stored = [file(8, null), file(9, null)];
        const own = version("my-own-model", 1, [file(1), ...stored]);
        const there = [other("elsewhere", [worker(peon.id, { modelsOnDisk: [ref(own)] })], [model(own)])];
        const list = (held: Sha256[]) => offers({ models: [], workers: [peon] }, there, new Set(held));
        expect(list([stored[0]!.sha256]).map((offer) => offer.missing)).toEqual([[stored[1]]]);
        expect(list([stored[0]!.sha256]).filter(addable)).toEqual([]);
        expect(list(stored.map((stored) => stored.sha256)).filter(addedWithAll).map((offer) => offer.version)).toEqual([own]);
    });

    it("adds a version here just as it is there: its plugin, kinds, files with their names and URLs, needs, licence, defaults and source", () => {
        const named = version("my-named-model", 4, [{ ...file(1), path: "model.onnx" }, { ...file(2, null), path: "model.onnx_data" }], { pluginVersion: null, licence: null });
        const { plugin, pluginVersion, kinds, files, requirements, licence, defaults, source } = named;
        expect(copyRequest(named)).toEqual({ plugin, pluginVersion, kinds, files: files.map(({ role, sha256, size, url, path }) => ({ role, sha256, size, url, path })), requirements, licence, defaults, source });
    });

    it("counts a loaded model among what a peon holds, once", () => {
        expect(heldBy(worker(peon.id, { loadedModel: ref(image), modelsOnDisk: [ref(embed)] }))).toEqual([ref(image), ref(embed)]);
        expect(heldBy(worker(peon.id, { loadedModel: ref(image), modelsOnDisk: [ref(image)] }))).toEqual([ref(image)]);
    });
});

describe("reading the other tAIverns", () => {
    const current = version("my-image-model", 3, [file(1), file(2, null)]);
    const older = version("my-image-model", 1, [file(3, null)]);
    const unheld = version("my-image-model", 2, [file(4, null)]);
    const peon = worker("my-peon");

    /** A reader of tAIverns `boards` and `models`, which records each call, and holds `held` in this tAIvern's store. */
    function reader(boards: Record<string, WorkerStatus[]>, models: Record<string, Model[]>, versions: ModelVersion[], held: Sha256[]) {
        const calls: string[] = [];
        const read: Reader = {
            board: async (poolId) => {
                calls.push(`board ${poolId}`);
                return { workers: boards[poolId] ?? [] } as Partial<BoardView> as BoardView;
            },
            models: async (poolId) => {
                calls.push(`models ${poolId}`);
                return models[poolId] ?? [];
            },
            modelVersions: async (poolId, name) => {
                calls.push(`versions ${poolId} ${name}`);
                return versions.filter((version) => version.name === name);
            },
            holdsFile: async (poolId, sha256) => {
                calls.push(`holds ${poolId} ${sha256}`);
                return held.includes(sha256);
            },
        };
        return { read, calls };
    }

    it("reads the boards of the other tAIverns alone, and the models only of those where a peon of this one holds some", async () => {
        const holding = worker(peon.id, { modelsOnDisk: [ref(current)] });
        const { read, calls } = reader({ elsewhere: [holding, worker("not-this-tAIverns-peon", { modelsOnDisk: [ref(older)] })], empty: [worker(peon.id)] }, { elsewhere: [model(current, 3)] }, [], []);
        const { others } = await readOthers(read, "here", [peon.id], [pool("here"), pool("elsewhere"), pool("empty")], false);
        expect(others).toEqual([other("elsewhere", [holding], [model(current, 3)])]);
        expect(calls.sort()).toEqual(["board elsewhere", "board empty", "models elsewhere"]);
    });

    it("reads a model's older versions only where a peon holds one, and keeps those it holds", async () => {
        const holding = worker(peon.id, { modelsOnDisk: [ref(older), ref(current)] });
        const { read, calls } = reader({ elsewhere: [holding] }, { elsewhere: [model(current, 3)] }, [current, unheld, older], []);
        const { others } = await readOthers(read, "here", [peon.id], [pool("elsewhere")], false);
        expect(others.map((other) => other.older)).toEqual([[older]]);
        expect(calls.filter((call) => call.startsWith("versions"))).toEqual([`versions elsewhere ${current.name}`]);
    });

    it("asks this tAIvern's store for the files with no URL of what is offered, and only when it has a store", async () => {
        const holding = worker(peon.id, { modelsOnDisk: [ref(older), ref(current)] });
        const stored = [current.files[1]!.sha256, older.files[0]!.sha256];
        const withStore = reader({ elsewhere: [holding] }, { elsewhere: [model(current, 3)] }, [current, older], [stored[0]!]);
        expect((await readOthers(withStore.read, "here", [peon.id], [pool("elsewhere")], true)).held).toEqual(new Set([stored[0]]));
        expect(withStore.calls.filter((call) => call.startsWith("holds")).sort()).toEqual(stored.map((sha256) => `holds here ${sha256}`).sort());
        const without = reader({ elsewhere: [holding] }, { elsewhere: [model(current, 3)] }, [current, older], stored);
        expect((await readOthers(without.read, "here", [peon.id], [pool("elsewhere")], false)).held).toEqual(new Set());
        expect(without.calls.filter((call) => call.startsWith("holds"))).toEqual([]);
    });
});
