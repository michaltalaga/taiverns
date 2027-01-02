// What a model's files are and could be updated to: where on the hub a file came from, how far its name says it is
// compressed, the newer and the bigger files of its repository, and what an update's draft comes to.

import type { Gpu, ModelFile, ModelVersion, PluginRole, WorkerStatus } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { fileUrl, type HubFile, type HubModel, hubSource } from "../src/hub";
import { type BetterFile, betterFile, betterFiles, bytesToFetch, fileChoices, filesGone, followFiles, hubPlace, mostVramGb, precisionOf, shouldFit, unchanged, updateState, versionIs, withFile } from "../src/model-updates";
import { draftFrom, type FileOrigin, type FileRow, rowName, versionRequest } from "../src/model-versions";

const gb = 1e9;
const commits = { before: "1".repeat(40), after: "2".repeat(40) };
/** A hash of a file, told apart by a word. */
const sha = (word: string) => [...word].map((letter) => letter.charCodeAt(0).toString(16)).join("").padEnd(64, "0");

const repository = (repo: string, files: HubFile[], changes: Partial<HubModel> = {}): HubModel => ({ repo, revision: "main", commit: commits.after, updatedAt: null, licence: "my-licence", files, gated: false, task: null, ...changes });
const hubFile = (path: string, sizeGb: number, sha256: string | null = sha(path)): HubFile => ({ path, size: sizeGb * gb, sha256 });
/** A file of a version, as it was taken from a repository before. */
const taken = (role: string, repo: string, file: HubFile, changes: Partial<ModelFile> = {}): ModelFile => ({ role, sha256: file.sha256!, size: file.size, url: fileUrl({ repo, commit: commits.before }, file.path), path: file.path, ...changes });

const q4 = hubFile("my-model-Q4_K_M.gguf", 4);
const q8 = hubFile("my-model-Q8_0.gguf", 8);
const full = hubFile("my-model-BF16.gguf", 16);
const projector = hubFile("projector-BF16.gguf", 1);
const mine = repository("my-org/my-model-GGUF", [q4, q8, full, projector]);

function version(files: ModelFile[], changes: Partial<ModelVersion> = {}): ModelVersion {
    return { name: "my-model", version: 3, plugin: "my-plugin", pluginVersion: null, kinds: ["llm.chat"], files, requirements: {}, licence: "my-licence", defaults: null, source: hubSource({ repo: mine.repo, commit: commits.before }), accountId: null, keyId: null, createdAt: new Date(0).toISOString(), ...changes };
}

const gpu = (vramTotalGb: number, ...backends: string[]): Gpu => ({ name: "my-gpu", backends, vramTotalGb, vramFreeGb: null });
const nvidia = (vramGb: number) => gpu(vramGb, "cuda", "vulkan");
const peon = (plugin: string, ...gpus: Gpu[]): WorkerStatus => ({ plugins: [{ name: plugin, version: "1.0", kinds: [] }], machine: { gpus, ramTotalGb: 1, ramFreeGb: 1 } }) as unknown as WorkerStatus;

const fromHub = (role: string, model: HubModel, file: HubFile): FileOrigin => ({ from: "hub", model, path: file.path, file: { role, sha256: file.sha256!, size: file.size, url: fileUrl(model, file.path), path: file.path } });
const nothingTyped = new Set<never>();

describe("where a file came from", () => {
    it("is read back from the URL a version keeps, whatever its path holds", () => {
        for (const path of ["model.gguf", "onnx/model fp16#1.onnx", "a/b/c?.bin"]) expect(hubPlace(fileUrl({ repo: "my-org/my-model", commit: commits.before }, path))).toEqual({ repo: "my-org/my-model", commit: commits.before, path });
    });

    it("is nowhere on the hub for a file of the tAIvern's store, or of another site", () => {
        for (const url of [null, "https://files.example/my-org/my-model/resolve/main/model.gguf", "https://huggingface.co/my-org/my-model", "https://huggingface.co/my-org/my-model/resolve/main/%E0%A4%A"]) expect([url, hubPlace(url)]).toEqual([url, null]);
    });
});

describe("how far a file is compressed", () => {
    it("is read from its name, in the forms the hub's files use", () => {
        const bits = { "m-Q8_0.gguf": 8, "m-Q4_K_M.gguf": 4, "m-UD-Q5_K_XL.gguf": 5, "m-IQ3_XS.gguf": 3, "m-BF16.gguf": 16, "m.f32.gguf": 32, "onnx/model_fp16.onnx": 16, "m_fp8_scaled.safetensors": 8, "onnx/model_int8.onnx": 8, "onnx/model_q4f16.onnx": 4, "Q6_K/m.gguf": 6 };
        for (const [path, expected] of Object.entries(bits)) expect([path, precisionOf(path)?.bits]).toEqual([path, expected]);
    });

    it("isn't made up for a name that doesn't say", () => {
        for (const path of ["model.safetensors", "Qwen3-4B-Instruct.gguf", "yolo11x-640.onnx", "vae_f8.safetensors", "my-q-model.gguf"]) expect([path, precisionOf(path)]).toEqual([path, null]);
    });
});

describe("the GPU memory the peons have", () => {
    it("is the most that one of the peons that run the plugin has", () => {
        expect(mostVramGb([peon("my-plugin", nvidia(6)), peon("my-plugin", gpu(12, "vulkan")), peon("other", nvidia(48))], "my-plugin")).toBe(12);
    });

    it("is that of the GPU the engines run on, not of a processor's own graphics beside it, which count the machine's RAM", () => {
        const processorGraphics = gpu(32, "vulkan");
        expect(mostVramGb([peon("my-plugin", nvidia(16), processorGraphics)], "my-plugin")).toBe(16);
        expect(mostVramGb([peon("my-plugin", processorGraphics, nvidia(16))], "my-plugin")).toBe(16);
        expect(mostVramGb([peon("my-plugin", gpu(12, "vulkan"), processorGraphics)], "my-plugin")).toBe(12);
    });

    it("isn't known with no such peon, or none with a GPU, and then neither is what fits", () => {
        expect(mostVramGb([peon("other", nvidia(48)), peon("my-plugin")], "my-plugin")).toBeNull();
        expect(shouldFit(1, null)).toBeNull();
    });

    it("leaves room beside a file for the model's work", () => {
        expect(shouldFit(8 * gb, 16)).toBe(true);
        expect(shouldFit(16 * gb, 16)).toBe(false);
    });
});

describe("a better file", () => {
    const better = (file: HubFile, model: HubModel, vramGb: number | null) => betterFile(taken("model", model.repo, file), model, vramGb);
    const found = (answer: BetterFile | null) => (answer === null ? null : [answer.why, answer.file.path]);

    it("is the same model in the biggest file that should fit", () => {
        expect(found(better(q4, mine, 16))).toEqual(["bigger", q8.path]);
        expect(found(better(q4, mine, 24))).toEqual(["bigger", full.path]);
        expect(better(q4, mine, 4)).toBeNull();
    });

    it("is never one of another model, nor one that only takes more room than the model was made in", () => {
        const others = repository("my-org/models", [q8, hubFile("my-other-model-BF16.gguf", 9), hubFile("my-model-F32.gguf", 10)]);
        expect(better(q8, others, 48)).toBeNull();
        expect(better(full, repository("my-org/models", [full, hubFile("my-model-F32.gguf", 32)]), 96)).toBeNull();
    });

    it("isn't a bigger one where no peon's GPU is known", () => {
        expect(better(q4, mine, null)).toBeNull();
    });

    it("is the file itself where it changed in its repository, by its hash, or by its size where the hub knows no hash", () => {
        const changed = (file: HubFile) => betterFile(taken("model", "my-org/m", hubFile("model.onnx", 1)), repository("my-org/m", [file]), 16);
        expect(found(changed(hubFile("model.onnx", 1, sha("new"))))).toEqual(["newer", "model.onnx"]);
        expect(found(changed(hubFile("model.onnx", 2, null)))).toEqual(["newer", "model.onnx"]);
        expect(changed(hubFile("model.onnx", 1))).toBeNull();
        expect(changed(hubFile("model.onnx", 1, null))).toBeNull();
        expect(changed(hubFile("moved/model.onnx", 2))).toBeNull();
    });

    it("isn't looked for in a repository the file isn't from", () => {
        expect(betterFile(taken("model", "my-org/other", q4), mine, 16)).toBeNull();
        expect(betterFile({ role: "model", sha256: q4.sha256!, size: q4.size, url: null, path: q4.path }, mine, 16)).toBeNull();
    });
});

describe("what is known of a model's updates", () => {
    const has = version([taken("model", mine.repo, q4), taken("mmproj", "my-org/gone", projector)]);

    it("waits for each of its repositories, then names each better file", () => {
        expect(updateState(has, new Map([[mine.repo, mine]]), 16).state).toBe("checking");
        const state = updateState(has, new Map([[mine.repo, mine], ["my-org/gone", repository("my-org/gone", [projector])]]), 16);
        expect(state.state === "better" && state.files.map((better) => [better.current.role, better.file.path])).toEqual([["model", q8.path]]);
    });

    it("says what it found where one repository can be read and another can't, and why one can't where it found nothing", () => {
        const failure = new Error("gated");
        expect(updateState(has, new Map<string, HubModel | Error>([[mine.repo, mine], ["my-org/gone", failure]]), 16).state).toBe("better");
        expect(updateState(has, new Map<string, HubModel | Error>([[mine.repo, mine], ["my-org/gone", failure]]), 4)).toEqual({ state: "failed", error: failure });
    });

    it("is that it has the best, or that nothing can be known of files that aren't from the hub", () => {
        expect(updateState(version([taken("model", mine.repo, q8)]), new Map([[mine.repo, mine]]), 16).state).toBe("best");
        expect(updateState(version([{ ...taken("model", mine.repo, q8), url: null }]), new Map(), 16).state).toBe("unknown");
    });
});

describe("the files to choose from", () => {
    const roles: PluginRole[] = [{ role: "mmproj", about: "The projector.", required: false, patterns: ["projector*.gguf"] }, { role: "model", about: "The model.", required: true, patterns: ["*.gguf"] }];
    const paths = (choices: { file: HubFile }[]) => choices.map((choice) => choice.file.path);

    it("are those its role takes, biggest first, and not the file itself", () => {
        expect(paths(fileChoices(taken("model", mine.repo, q8), [mine], roles))).toEqual([full.path, q4.path]);
    });

    it("are of every repository read, as a newer model's own", () => {
        const next = repository("my-org/my-model-2-GGUF", [hubFile("my-model-2-Q8_0.gguf", 9)]);
        expect(paths(fileChoices(taken("model", mine.repo, full), [mine, next], roles))).toEqual(["my-model-2-Q8_0.gguf", q8.path, q4.path]);
    });

    it("are the same model's at other precisions where the plugin says nothing of its files", () => {
        expect(paths(fileChoices(taken("model", mine.repo, q8), [mine], null))).toEqual([full.path, q4.path]);
    });
});

describe("what a version is", () => {
    it("is its biggest file's repository and precision, or the file's name where it isn't from the hub", () => {
        expect(versionIs(version([taken("mmproj", "my-org/other", projector), taken("model", mine.repo, q8)]), null)).toBe("my-model-GGUF, Q8_0");
        expect(versionIs(version([taken("model", "my-org/my-model", hubFile("model.safetensors", 1))]), null)).toBe("my-model");
        expect(versionIs(version([{ ...taken("model", mine.repo, q8), url: null }]), null)).toBe(q8.path);
        expect(versionIs(version([{ ...taken("model", mine.repo, q8), url: null, path: null }]), null)).toBeNull();
    });

    it("goes by the file its plugin needs first, however big the others are", () => {
        const roles: PluginRole[] = [{ role: "extra", about: "", required: false, patterns: [] }, { role: "model", about: "", required: true, patterns: [] }];
        expect(versionIs(version([taken("extra", "my-org/other", full), taken("model", mine.repo, q4)]), roles)).toBe("my-model-GGUF, Q4_K_M");
    });
});

describe("an update's draft", () => {
    const base = version([taken("model", mine.repo, q4), taken("mmproj", mine.repo, projector)], { requirements: { vramGb: 6 } });
    const swapped = (from: ModelVersion, model: HubModel, file: HubFile) => {
        const draft = draftFrom(from);
        return { ...draft, files: withFile(draft.files, draft.files[0]!.origin, fromHub(draft.files[0]!.role, model, file)) };
    };
    const names = (rows: readonly FileRow[]) => rows.map(rowName);

    it("puts a file in another's place, in its role and under its own name, and leaves the others", () => {
        const draft = swapped(base, mine, q8);
        expect(draft.files.map((row) => row.role)).toEqual(["model", "mmproj"]);
        expect(names(draft.files)).toEqual([q8.path, projector.path]);
        expect(draft.files.map((row, index) => unchanged(base.files[index]!, row))).toEqual([false, true]);
        expect(bytesToFetch(base, draft.files)).toBe(q8.size);
        expect(filesGone(base, draft.files.slice(1))).toEqual([base.files[0]]);
    });

    it("keeps a name the version gave its file, which its other files may look for", () => {
        const renamed = version([taken("model", mine.repo, q4, { path: "weights.gguf" }), base.files[1]!]);
        expect(names(swapped(renamed, mine, q8).files)).toEqual(["weights.gguf", projector.path]);
    });

    it("names the files it keeps of a version made before files had names, so that the version names them all", () => {
        const nameless = version(base.files.map((file) => ({ ...file, path: null })));
        const draft = swapped(nameless, mine, q8);
        expect(names(draft.files)).toEqual([q8.path, projector.path]);
        expect(versionRequest(draft).problems).toEqual([]);
    });

    it("is the version again once each file is put back", () => {
        const draft = swapped(base, mine, q8);
        const back = { ...draft, files: withFile(draft.files, draft.files[0]!.origin, { from: "version", version: base.version, file: base.files[0]! }) };
        expect(versionRequest(followFiles(back, base, nothingTyped, 16)).request).toEqual(versionRequest(draftFrom(base)).request);
    });

    it("moves the source to the commit its files are taken at, and asks for as much more GPU memory as they have grown, up to what the peons have", () => {
        const after = followFiles(swapped(base, mine, q8), base, nothingTyped, 16);
        expect(after.source).toBe(hubSource(mine));
        expect(Number(after.vramGb)).toBeGreaterThan(6);
        expect(Number(after.vramGb)).toBeLessThanOrEqual(16);
        expect(followFiles(swapped(base, mine, full), base, nothingTyped, 12).vramGb).toBe("12");
        expect(followFiles(swapped(version(base.files), mine, q8), version(base.files), nothingTyped, 16).vramGb).toBe("");
    });

    it("takes the source and licence of another repository only once none of its files are from its own", () => {
        const next = repository("my-org/my-model-2", [q8], { licence: "another-licence" });
        const mixed = followFiles(swapped(base, next, q8), base, nothingTyped, 16);
        expect([mixed.source, mixed.licence]).toEqual([base.source, base.licence]);
        const alone = version([base.files[0]!]);
        const moved = followFiles(swapped(alone, next, q8), alone, nothingTyped, 16);
        expect([moved.source, moved.licence]).toEqual([hubSource(next), "another-licence"]);
    });

    it("leaves what the person typed", () => {
        const typed = { ...swapped(base, mine, q8), source: "mine", licence: "my own", vramGb: "3" };
        expect(followFiles(typed, base, new Set(["source", "licence", "vramGb"] as const), 16)).toEqual(typed);
    });

    it("counts better files of a version once each, whichever of its repositories was read first", () => {
        expect(betterFiles(base, [repository("my-org/other", [q8]), mine], 16).map((better) => better.file.path)).toEqual([q8.path]);
    });
});
