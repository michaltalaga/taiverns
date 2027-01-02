// Adding models from the dashboard: hashing files a piece at a time, following an upload plan, a file picked from disk
// from hashing to upload, reading the hub's metadata, the form's checks, and what it guesses of a model from where it is.
// The tests compare with what they put in, or with Node's own SHA-256, never with words the code writes.

import { createHash } from "node:crypto";
import type { Model, ModelVersion, Plugin, PluginRole, UploadPart, UploadResponse, WorkerStatus } from "@taiverns/shared";
import { modelNamePattern } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { serially } from "../src/hashing";
import { fileSha256, fileUrl, type HubModel, hubSource, inFolder, kindsOfTask, maxHashedBytes, metadataUrl, parseMetadata, parseRepo, readModel, sourcePage, taskKinds } from "../src/hub";
import { choosePlugin, fillDraft, fit, folderOf, guessRoles, kindsFor, mainPath, matches, modelName, nameFromFile, nameFromRepo, proposal, roleFor } from "../src/model-guesses";
import { LocalFile, type LocalFileWork } from "../src/local-file";
import { draftFrom, emptyDraft, type FileRow, holders, missingRoles, type PluginChoice, pluginChoices, rowName, splitList, type VersionDraft, versionRequest, withName } from "../src/model-versions";
import { hashBlob, Sha256 } from "../src/sha256";
import { corsRule, partAttempts, TransferError, type UploadTransport, uploadFile } from "../src/uploads";

/** Bytes from a seeded generator, so that every run hashes the same. */
function bytes(length: number, seed = 1): Uint8Array<ArrayBuffer> {
    const data = new Uint8Array(length);
    let state = seed;
    for (let index = 0; index < length; index++) {
        state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
        data[index] = state >>> 24;
    }
    return data;
}

const nodeSha256 = (data: Uint8Array) => createHash("sha256").update(data).digest("hex");
const sha = (seed: number) => nodeSha256(bytes(16, seed));

describe("hashing", () => {
    it("gives the sha256 Node gives, for lengths around a block's edges", () => {
        for (const length of [0, 1, 3, 55, 56, 57, 63, 64, 65, 119, 120, 127, 128, 129, 1000, 4097]) {
            const data = bytes(length, length + 7);
            expect([length, new Sha256().update(data).digest()]).toEqual([length, nodeSha256(data)]);
        }
    });

    it("gives the same hash however the bytes are cut into pieces", () => {
        const data = bytes(777);
        for (const piece of [1, 7, 63, 64, 65, 200]) {
            const hash = new Sha256();
            for (let offset = 0; offset < data.length; offset += piece) hash.update(data.subarray(offset, offset + piece));
            expect([piece, hash.digest()]).toEqual([piece, nodeSha256(data)]);
        }
    });

    it("refuses more bytes once digested", () => {
        const hash = new Sha256();
        hash.digest();
        expect(() => hash.update(bytes(1))).toThrow();
    });

    it("hashes a file a chunk at a time, saying how far it got after each", async () => {
        const data = bytes(10_000);
        const heard: number[] = [];
        expect(await hashBlob(new Blob([data]), (hashed) => heard.push(hashed), undefined, 4096)).toBe(nodeSha256(data));
        expect(heard).toEqual([4096, 8192, data.length]);
        expect(await hashBlob(new Blob([]))).toBe(nodeSha256(new Uint8Array(0)));
    });

    it("stops when told to", async () => {
        const stop = new AbortController();
        stop.abort();
        await expect(hashBlob(new Blob([bytes(10_000)]), undefined, stop.signal, 4096)).rejects.toBe(stop.signal.reason);
    });

    it("hashes files one after another, going on after one fails", async () => {
        const queue = serially();
        const order: string[] = [];
        let release!: () => void;
        const first = queue(() => new Promise<void>((resolve) => (release = resolve)).then(() => order.push("first")));
        const second = queue(async () => {
            order.push("second");
            throw new Error("the second fails");
        });
        const third = queue(async () => order.push("third"));
        await Promise.resolve();
        expect(order).toEqual([]);
        release();
        await first;
        await expect(second).rejects.toThrow();
        await third;
        expect(order).toEqual(["first", "second", "third"]);
    });
});

/** A transport that keeps what it was asked to send, fails parts as told, and answers each with the ETag `etagOf` gives, if any. */
function transport(response: UploadResponse, failures: Map<number, TransferError[]> = new Map(), etagOf: (part: UploadPart) => string | null = (part) => `etag-${part.offset}`) {
    const sent: { part: UploadPart; bytes: Uint8Array }[] = [];
    const completed: unknown[] = [];
    const fake: UploadTransport = {
        ask: async () => response,
        send: async (part, blob, progress) => {
            const failure = failures.get(part.offset)?.shift();
            progress(Math.floor(part.length / 2));
            if (failure !== undefined) throw failure;
            sent.push({ part, bytes: new Uint8Array(await blob.arrayBuffer()) });
            progress(part.length);
            return etagOf(part);
        },
        complete: async (complete, body) => {
            completed.push({ complete, body });
        },
    };
    return { fake, sent, completed };
}

function plan(size: number, partBytes: number, complete: boolean): UploadResponse {
    const parts: UploadPart[] = [];
    for (let offset = 0; offset < size; offset += partBytes) parts.push({ method: "PUT", url: `http://localhost/part/${offset}`, headers: { "Content-Type": "application/octet-stream" }, offset, length: Math.min(partBytes, size - offset) });
    return { sha256: sha(1), exists: false, upload: { parts, complete: complete ? { method: "POST", url: "http://localhost/complete", headers: {} } : null, expiresAt: new Date(0).toISOString() } };
}

describe("uploading", () => {
    const data = bytes(1000);
    const file = new Blob([data]);

    it("sends nothing for a file the tAIvern holds", async () => {
        const { fake, sent, completed } = transport({ sha256: sha(1), exists: true, upload: null });
        expect(await uploadFile(file, sha(1), fake, () => {})).toBe(false);
        expect([sent.length, completed.length]).toEqual([0, 0]);
    });

    it("sends each part's own bytes, then completes with each part's ETag in order", async () => {
        const response = plan(data.length, 300, true);
        const { fake, sent, completed } = transport(response);
        const heard: number[] = [];
        expect(await uploadFile(file, sha(1), fake, (sentBytes) => heard.push(sentBytes))).toBe(true);
        expect(sent.map((entry) => entry.part)).toEqual(response.upload!.parts);
        for (const { part, bytes: got } of sent) expect(got).toEqual(data.subarray(part.offset, part.offset + part.length));
        expect(completed).toEqual([{ complete: response.upload!.complete, body: { parts: response.upload!.parts.map((part, index) => ({ partNumber: index + 1, etag: `etag-${part.offset}` })) } }]);
        expect(heard).toEqual([...heard].sort((a, b) => a - b));
        expect(heard.at(-1)).toBe(data.length);
    });

    it("ends a plan of one request with that request, when it has nothing to complete", async () => {
        const { fake, sent, completed } = transport(plan(data.length, data.length, false));
        await uploadFile(file, sha(1), fake, () => {});
        expect([sent.length, completed.length]).toEqual([1, 0]);
    });

    it("needs no ETag of a request when there is nothing to complete", async () => {
        const { fake, sent } = transport(plan(data.length, data.length, false), new Map(), () => null);
        expect(await uploadFile(file, sha(1), fake, () => {})).toBe(true);
        expect(sent.length).toBe(1);
    });

    it("doesn't complete, nor send more, when a part's response shows no ETag to complete it with", async () => {
        const response = plan(data.length, 300, true);
        const { fake, sent, completed } = transport(response, new Map(), (part) => (part.offset === 300 ? null : `etag-${part.offset}`));
        const failure = await uploadFile(file, sha(1), fake, () => {}).then(() => null, (error: unknown) => error);
        expect(failure).toBeInstanceOf(TransferError);
        expect((failure as TransferError).retry).toBe(false);
        expect(sent.map((entry) => entry.part.offset)).toEqual([0, 300]);
        expect(completed).toEqual([]);
    });

    it("tries a part again when the network failed it, as often as it may", async () => {
        const flaky = () => new TransferError("the network failed", true);
        const recovers = transport(plan(data.length, 500, true), new Map([[500, Array.from({ length: partAttempts - 1 }, flaky)]]));
        await uploadFile(file, sha(1), recovers.fake, () => {});
        expect(recovers.sent.map((entry) => entry.part.offset)).toEqual([0, 500]);

        const gone = flaky();
        const fails = transport(plan(data.length, 500, true), new Map([[500, [...Array.from({ length: partAttempts - 1 }, flaky), gone]]]));
        await expect(uploadFile(file, sha(1), fails.fake, () => {})).rejects.toBe(gone);
        expect(fails.completed).toEqual([]);
    });

    it("doesn't try again a part that was refused", async () => {
        const refused = new TransferError("refused", false);
        const { fake, sent } = transport(plan(data.length, 500, true), new Map([[0, [refused]]]));
        await expect(uploadFile(file, sha(1), fake, () => {})).rejects.toBe(refused);
        expect(sent).toEqual([]);
    });

    it("stops when told to", async () => {
        const stop = new AbortController();
        stop.abort();
        const { fake, sent } = transport(plan(data.length, 500, true));
        await expect(uploadFile(file, sha(1), fake, () => {}, stop.signal)).rejects.toBe(stop.signal.reason);
        expect(sent).toEqual([]);
    });

    it("lets this page's own site upload to a bucket, and no other", () => {
        const origin = "https://dashboard.example";
        expect(JSON.stringify(corsRule(origin))).toContain(origin);
        expect(corsRule(origin)).not.toEqual(corsRule("https://elsewhere.example"));
    });
});

/** Work that hashes and uploads as told, and remembers what it did. */
function work(options: { held?: boolean; hashFailures?: number } = {}) {
    const calls: string[] = [];
    let hashFailures = options.hashFailures ?? 0;
    const done: LocalFileWork = {
        hash: async (file, progress) => {
            calls.push("hash");
            progress(file.size);
            if (hashFailures-- > 0) throw new Error("the disk failed");
            return nodeSha256(new Uint8Array(await file.arrayBuffer()));
        },
        holds: async () => {
            calls.push("holds");
            return options.held ?? false;
        },
        upload: async (file, _sha256, progress) => {
            calls.push("upload");
            progress(file.size);
            return !(options.held ?? false);
        },
    };
    return { done, calls };
}

const picked = (data: Uint8Array<ArrayBuffer>, name = "model.safetensors") => new File([data], name);

describe("a file picked from disk", () => {
    it("is hashed and checked as soon as it is picked, then sent when the version is added", async () => {
        const data = bytes(100);
        const { done, calls } = work();
        const local = new LocalFile(picked(data), done);
        const stages: string[] = [];
        local.onChange(() => stages.push(local.stage));
        await local.prepare();
        expect([local.sha256, local.held, local.stage]).toEqual([nodeSha256(data), false, "toUpload"]);
        expect(stages).toContain("hashing");
        await local.upload();
        expect([local.uploaded, local.sentBytes, local.stage]).toEqual([true, data.length, "uploaded"]);
        expect(calls).toEqual(["hash", "holds", "upload"]);
        await local.upload();
        expect(calls).toEqual(["hash", "holds", "upload"]);
    });

    it("isn't sent when the tAIvern holds it", async () => {
        const { done } = work({ held: true });
        const local = new LocalFile(picked(bytes(100)), done);
        await local.prepare();
        expect(local.stage).toBe("held");
        await local.upload();
        expect([local.uploaded, local.stage]).toEqual([false, "held"]);
    });

    it("keeps what went wrong, and hashes again when asked", async () => {
        const { done, calls } = work({ hashFailures: 1 });
        const local = new LocalFile(picked(bytes(100)), done);
        await local.prepare();
        expect([local.stage, local.error === null]).toEqual(["failed", false]);
        await local.prepare();
        expect([local.stage, local.error]).toEqual(["toUpload", null]);
        expect(calls).toEqual(["hash", "hash", "holds"]);
    });

    it("is sent again after an upload failed", async () => {
        const { done, calls } = work();
        const failure = new Error("the store refused it");
        let failures = 1;
        const local = new LocalFile(picked(bytes(100)), { ...done, upload: async (...args) => (failures-- > 0 ? Promise.reject(failure) : done.upload(...args)) });
        await expect(local.upload()).rejects.toBe(failure);
        expect([local.stage, local.error]).toEqual(["failed", failure]);
        await local.upload();
        expect([local.stage, local.error, local.uploaded]).toEqual(["uploaded", null, true]);
        expect(calls).toEqual(["hash", "holds", "upload"]);
    });

    it("can't be sent while it is still being hashed, nor once taken off the form", async () => {
        let finish!: (sha256: string) => void;
        const local = new LocalFile(picked(bytes(100)), { ...work().done, hash: () => new Promise((resolve) => (finish = resolve)) });
        const preparing = local.prepare();
        await expect(local.upload()).rejects.toThrow();
        finish(sha(2));
        await preparing;
        local.stop();
        expect(local.stage).toBe("stopped");
        await expect(local.upload()).rejects.toThrow();
    });
});

describe("the hub", () => {
    const model: HubModel = { repo: "my-org/my-image-model", revision: "main", commit: "0123456789abcdef0123456789abcdef01234567", updatedAt: null, licence: null, files: [], gated: false, task: null };

    it("reads a repository from its name or its page's address, with the revision the address names", () => {
        const repo = model.repo;
        expect(parseRepo(` ${repo} `)).toEqual({ repo, revision: null, folder: null });
        expect(parseRepo(`https://huggingface.co/${repo}`)).toEqual({ repo, revision: null, folder: null });
        expect(parseRepo(`https://huggingface.co/${repo}/tree/v2`)).toEqual({ repo, revision: "v2", folder: null });
        expect(parseRepo(`https://huggingface.co/${repo}/blob/${model.commit}/model.safetensors`)).toEqual({ repo, revision: model.commit, folder: null });
        for (const typed of ["my-image-model", "https://example.com/my-org/my-image-model", "my-org/my image model", ""]) expect([typed, parseRepo(typed)]).toEqual([typed, null]);
    });

    it("reads the folder a repository's address names, and keeps only the files in it", () => {
        const [folder, inner] = ["small weights", "q4"];
        expect(parseRepo(`https://huggingface.co/${model.repo}/tree/main/${encodeURIComponent(folder)}/${inner}`)).toEqual({ repo: model.repo, revision: "main", folder: `${folder}/${inner}` });

        const files = ["README.md", "model.gguf", `${inner}/model.gguf`, `${inner}/more/vae.gguf`, `${inner}-other/model.gguf`].map((path) => ({ path, size: 1, sha256: null }));
        const read = inFolder({ ...model, files }, inner);
        expect(read.files.map((file) => file.path)).toEqual([files[2]!.path, files[3]!.path]);
        expect(read.folder).toBe(inner);
        expect(() => inFolder({ ...model, files }, "q8")).toThrow();
    });

    it("pins each file's URL to the commit, escaping the path but not its folders", () => {
        const url = new URL(fileUrl(model, "vae/my weights.safetensors"));
        expect(url.pathname.includes(model.commit)).toBe(true);
        expect(url.pathname.endsWith("/vae/my%20weights.safetensors")).toBe(true);
        expect(url.pathname.startsWith(`/${model.repo}/`)).toBe(true);
        expect(fileUrl({ ...model, commit: "another" }, "model.safetensors")).not.toBe(fileUrl(model, "model.safetensors"));
        expect(new URL(metadataUrl(model.repo, "refs/pr/1")).pathname.endsWith(`/${encodeURIComponent("refs/pr/1")}`)).toBe(true);
        expect(hubSource(model)).toContain(model.repo);
        expect(hubSource(model)).toContain(model.commit);
        const page = new URL(sourcePage(hubSource(model))!);
        expect([page.pathname.startsWith(`/${model.repo}/`), page.pathname.endsWith(`/${model.commit}`)]).toEqual([true, true]);
        expect(sourcePage("my-own-source")).toBeNull();
    });

    it("takes a big file's sha256 and size from its LFS pointer, and leaves a small file's to be hashed", () => {
        const lfs = { sha256: sha(3), size: 12_000_000_000 };
        const read = parseMetadata(model.repo, "main", { sha: model.commit, cardData: { license: "my-licence" }, gated: "manual", siblings: [{ rfilename: "model.safetensors", size: 135, lfs }, { rfilename: "config.json", size: 665 }] });
        expect(read).toEqual({ ...model, licence: "my-licence", gated: true, files: [{ path: "model.safetensors", size: lfs.size, sha256: lfs.sha256 }, { path: "config.json", size: 665, sha256: null }] });
        expect(parseMetadata(model.repo, "main", { sha: model.commit, gated: false, siblings: [] })).toMatchObject({ licence: null, gated: false });
        expect(() => parseMetadata(model.repo, "main", { error: "not a model" })).toThrow();
    });

    it("takes what the model card says the model does, and the name of a licence the hub has no id for", () => {
        const task = "text-to-image";
        const read = (fields: object) => parseMetadata(model.repo, "main", { sha: model.commit, siblings: [], ...fields });
        expect(read({ pipeline_tag: task }).task).toBe(task);
        expect(read({ cardData: { pipeline_tag: task } }).task).toBe(task);
        expect(read({}).task).toBeNull();
        expect(read({ cardData: { license: "other", license_name: "my-licence" } }).licence).toBe("my-licence");
        expect(read({ cardData: { license: "other" } }).licence).toBe("other");
        expect(read({ cardData: {}, tags: ["diffusers", "license:my-licence"] }).licence).toBe("my-licence");
        expect(read({ cardData: { license: "my-licence" }, tags: ["license:another-licence"] }).licence).toBe("my-licence");
    });

    it("hints at kinds from what a model card says the model does, and at none for what no kind does", () => {
        for (const [task, kinds] of Object.entries(taskKinds)) expect(kindsOfTask(task)).toEqual(kinds);
        expect(kindsOfTask("a-task-of-its-own")).toEqual([]);
        expect(kindsOfTask(null)).toEqual([]);
    });

    it("sends a token only when one is given, and says which repository it couldn't read", async () => {
        const asked: RequestInit[] = [];
        const answers = (status: number) => async (_url: string, init: RequestInit) => {
            asked.push(init);
            return new Response(JSON.stringify({ sha: model.commit, siblings: [] }), { status });
        };
        await readModel(answers(200), model.repo, "main", null);
        await readModel(answers(200), model.repo, "main", "my-token");
        expect(asked.map((init) => new Headers(init.headers).get("Authorization"))).toEqual([null, "Bearer my-token"]);
        await expect(readModel(answers(404), model.repo, "main", null)).rejects.toThrow(model.repo);
    });

    it("downloads and hashes a small file kept in Git, and only that", async () => {
        const data = bytes(2000);
        const fetched: string[] = [];
        const fetcher = async (url: string) => {
            fetched.push(url);
            return new Response(data);
        };
        expect(await fileSha256(fetcher, model, { path: "config.json", size: data.length, sha256: null }, null)).toBe(nodeSha256(data));
        expect(fetched).toEqual([fileUrl(model, "config.json")]);
        expect(await fileSha256(fetcher, model, { path: "model.safetensors", size: 1, sha256: sha(4) }, null)).toBe(sha(4));
        await expect(fileSha256(fetcher, model, { path: "big.bin", size: maxHashedBytes + 1, sha256: null }, null)).rejects.toThrow();
        expect(fetched.length).toBe(1);
    });
});

function version(changes: Partial<ModelVersion> = {}): ModelVersion {
    return {
        name: "my-image-model",
        version: 2,
        plugin: "my-plugin",
        pluginVersion: "1.2",
        kinds: ["image.generate", "image.edit"],
        files: [
            { role: "diffusion", sha256: sha(5), size: 1200, url: "https://hub.example/model.safetensors", path: null },
            { role: "vae", sha256: sha(6), size: 250, url: null, path: null },
        ],
        requirements: { gpu: ["cuda", "vulkan"], vramGb: 8, ramGb: 16 },
        licence: "my-licence",
        defaults: { steps: 30, cfg: 4.5 },
        source: "my-source",
        accountId: null,
        keyId: null,
        createdAt: new Date(0).toISOString(),
        ...changes,
    };
}

const fields = (problems: { field: string }[]) => [...new Set(problems.map((problem) => problem.field))].sort();

describe("the form", () => {
    it("starts from a version and, left as it is, asks for that version again, so that the server changes nothing", () => {
        const base = version();
        const { request, problems } = versionRequest(draftFrom(base));
        expect(problems).toEqual([]);
        expect(request).toEqual({ plugin: base.plugin, pluginVersion: base.pluginVersion, kinds: base.kinds, files: base.files, requirements: base.requirements, licence: base.licence, defaults: base.defaults, source: base.source });
        const bare = version({ pluginVersion: null, requirements: {}, licence: null, defaults: null, source: null });
        expect(versionRequest(draftFrom(bare)).request).toMatchObject({ pluginVersion: null, requirements: {}, licence: null, defaults: null, source: null });
    });

    it("trims what was typed, and splits lists at commas and spaces", () => {
        const draft: VersionDraft = { ...draftFrom(version()), plugin: "  my-plugin ", kinds: "image.generate,  image.edit image.generate", gpu: " cuda ", vramGb: " 12 ", ramGb: "", pluginVersion: " ", defaults: " " };
        expect(versionRequest(draft).request).toMatchObject({ plugin: "my-plugin", kinds: ["image.generate", "image.edit"], requirements: { gpu: ["cuda"], vramGb: 12 }, pluginVersion: null, defaults: null });
        expect(splitList(" a, b ,,c a ")).toEqual(["a", "b", "c"]);
    });

    it("says which field keeps the version from being added", () => {
        const good = draftFrom(version());
        const cases: [Partial<VersionDraft>, string][] = [
            [{ name: " " }, "name"],
            [{ name: "my image model" }, "name"],
            [{ plugin: "" }, "plugin"],
            [{ kinds: " , " }, "kinds"],
            [{ vramGb: "lots" }, "vramGb"],
            [{ ramGb: "-1" }, "ramGb"],
            [{ defaults: "{ steps: 30 }" }, "defaults"],
            [{ pluginVersion: "1".repeat(51) }, "pluginVersion"],
            [{ files: [] }, "files"],
        ];
        for (const [change, field] of cases) {
            const { request, problems } = versionRequest({ ...good, ...change });
            expect([field, request, fields(problems)]).toEqual([field, null, [field]]);
        }
        expect(modelNamePattern.test(good.name)).toBe(true);
    });

    it("names each file that lacks a role, shares one, or isn't hashed yet", () => {
        const kept = draftFrom(version()).files;
        const unnamed: FileRow = { ...kept[0]!, role: " " };
        const twin: FileRow = { ...kept[1]!, role: kept[0]!.role };
        const { problems } = versionRequest({ ...draftFrom(version()), files: [kept[0]!, unnamed, twin, kept[1]!] });
        expect(problems.map((problem) => problem.row)).toEqual([kept[0], unnamed, twin]);
        expect(fields(problems)).toEqual(["files"]);
    });

    it("waits for a file being hashed, and stops at one that couldn't be", async () => {
        const hashing = new LocalFile(picked(bytes(10)), { ...work().done, hash: () => new Promise(() => {}) });
        void hashing.prepare();
        const failed = new LocalFile(picked(bytes(10), "vae.safetensors"), work({ hashFailures: 1 }).done);
        await failed.prepare();
        const rows: FileRow[] = [{ role: "diffusion", origin: { from: "disk", local: hashing } }, { role: "vae", origin: { from: "disk", local: failed } }];
        const { problems } = versionRequest({ ...draftFrom(version()), files: rows });
        expect(problems.map((problem) => [problem.row, problem.pending])).toEqual([[rows[0], true], [rows[1], false]]);
    });

    it("sends a file from disk by its hash and size, with no URL: the peons fetch it from the tAIvern's store", async () => {
        const data = bytes(321);
        const local = new LocalFile(picked(data), work().done);
        await local.prepare();
        const { request } = versionRequest({ ...emptyDraft("my-own-model"), plugin: "my-plugin", kinds: "image.generate", files: [{ role: "diffusion", origin: { from: "disk", local } }] });
        expect(request?.files).toEqual([{ role: "diffusion", sha256: nodeSha256(data), size: data.length, url: null, path: local.name }]);
    });

    it("names each file as it is named, its path in the repository or on this computer, or as typed, and keeps a version's names", async () => {
        const local = new LocalFile(picked(bytes(12), "my weights.safetensors"), work().done);
        await local.prepare();
        const hub = hubRow("unet/diffusion.safetensors", "diffusion", 7);
        const disk: FileRow = { role: "vae", origin: { from: "disk", local } };
        const draft = { ...emptyDraft("my-own-model"), plugin: "my-plugin", kinds: "image.generate", files: [hub, disk] };

        expect(versionRequest(draft).request?.files.map((file) => file.path)).toEqual(["unet/diffusion.safetensors", local.name]);
        const renamed = withName(disk, "unet/vae.safetensors");
        expect(versionRequest({ ...draft, files: [hub, renamed] }).request?.files.map((file) => file.path)).toEqual(["unet/diffusion.safetensors", "unet/vae.safetensors"]);
        expect(rowName(withName(renamed, " "))).toBe(local.name);

        const named = version({ files: [{ role: "model", sha256: sha(7), size: 70, url: null, path: "onnx/model.onnx" }, { role: "data", sha256: sha(8), size: 80, url: null, path: "onnx/model.onnx_data" }] });
        expect(versionRequest(draftFrom(named)).request?.files).toEqual(named.files);
        expect(versionRequest(draftFrom(version())).request?.files.map((file) => file.path)).toEqual([null, null]);
    });

    it("refuses names the server would, at the file they are about, and a file without one beside files with names", async () => {
        const local = new LocalFile(picked(bytes(12), "model.onnx"), work().done);
        await local.prepare();
        const disk: FileRow = { role: "model", origin: { from: "disk", local } };
        const draft = { ...emptyDraft("my-own-model"), plugin: "my-plugin", kinds: "image.matte", files: [disk] };
        const nameProblems = (rows: FileRow[]) => versionRequest({ ...draft, files: rows }).problems.filter((problem) => problem.name).map((problem) => problem.row);

        for (const bad of ["../model.onnx", "/model.onnx", "onnx\\model.onnx", "CON.onnx", "onnx/"]) expect([bad, nameProblems([withName(disk, bad)])]).toEqual([bad, [expect.objectContaining({ path: bad })]]);
        const twin = withName({ ...hubRow("other/model.onnx", "data", 3) }, "MODEL.onnx");
        expect(nameProblems([disk, twin])).toEqual([twin]);
        const folder = hubRow("model.onnx/weights.bin", "data", 4);
        expect(nameProblems([disk, folder])).toEqual([disk]);
        const old = draftFrom(version()).files;
        expect(nameProblems([disk, ...old])).toEqual(old);
        expect(nameProblems(old)).toEqual([]);
        expect(versionRequest({ ...draft, files: [disk, withName(old[0]!, "vae.safetensors"), withName(old[1]!, "weights/vae.safetensors")] }).request?.files.map((file) => file.path)).toEqual(["model.onnx", "vae.safetensors", "weights/vae.safetensors"]);
    });
});

function worker(id: string, changes: Partial<WorkerStatus> = {}): WorkerStatus {
    return { id, accountId: "my-account", activity: "idle", version: null, plugins: null, machine: null, loadedModel: null, modelsOnDisk: [], filesOnDisk: 0, cache: null, job: null, readySince: null, lastSeenAt: new Date(0).toISOString(), servesPage: true, stats: { succeeded: 0, failed: 0, lost: 0, averageMs: null }, ...changes };
}

describe("what the peons hold", () => {
    const ref = { name: "my-image-model", version: 2 };

    it("lists a peon that has a version loaded once, apart from those that have it on disk", () => {
        const loaded = worker("a", { loadedModel: ref, modelsOnDisk: [ref] });
        const onDisk = worker("b", { modelsOnDisk: [{ ...ref, version: 1 }, ref] });
        const older = worker("c", { loadedModel: { ...ref, version: 1 }, modelsOnDisk: [{ ...ref, version: 1 }] });
        const other = worker("d", { modelsOnDisk: [{ name: "my-other-model", version: 2 }] });
        expect(holders([loaded, onDisk, older, other], ref)).toEqual({ loaded: [loaded], onDisk: [onDisk] });
    });

    it("offers the plugins the peons run and the models name, newest versions first, with the peons that run each", () => {
        const plugin = (version: string, kinds: string[]): Plugin => ({ name: "my-plugin", version, kinds });
        const workers = [worker("a", { plugins: [plugin("1.9", ["image.generate"])] }), worker("b", { plugins: [plugin("1.10", ["image.edit"])] })];
        const models: Model[] = [{ name: "my-image-model", current: version({ plugin: "my-other-plugin", kinds: ["image.embed"] }), versions: 1, createdAt: new Date(0).toISOString(), updatedAt: new Date(0).toISOString() }];
        expect(pluginChoices(workers, models)).toEqual([
            { name: "my-other-plugin", versions: [], kinds: ["image.embed"], roles: null, peons: [] },
            { name: "my-plugin", versions: ["1.10", "1.9"], kinds: ["image.generate", "image.edit"], roles: null, peons: workers },
        ]);
    });

    it("takes what a plugin says of its files from its newest version that says, whichever peon runs it", () => {
        const said = (about: string): PluginRole[] => [{ role: "weights", about, required: true, patterns: ["*"] }];
        const plugin = (version: string, roles?: PluginRole[]): Plugin => ({ name: "my-plugin", version, kinds: ["image.generate"], ...(roles === undefined ? {} : { roles }) });
        const workers = [worker("a", { plugins: [plugin("1.2", said("older"))] }), worker("b", { plugins: [plugin("1.10", said("newer"))] }), worker("c", { plugins: [plugin("2.0")] })];
        expect(pluginChoices(workers, []).map((choice) => choice.roles)).toEqual([said("newer")]);
        expect(pluginChoices([workers[2]!], []).map((choice) => choice.roles)).toEqual([null]);
    });
});

const hubModel: HubModel = { repo: "my-org/my-image-model", revision: "main", commit: "0123456789abcdef0123456789abcdef01234567", updatedAt: null, licence: null, files: [], gated: false, task: null };
const role = (name: string, patterns: string[], required = true): PluginRole => ({ role: name, about: `the ${name}`, required, patterns });
const hubRow = (path: string, rowRole = "", size = 1): FileRow => ({ role: rowRole, origin: { from: "hub", model: hubModel, path, file: { role: rowRole, sha256: sha(size), size, url: fileUrl(hubModel, path), path } } });
const choiceOf = (name: string, changes: Partial<PluginChoice> = {}): PluginChoice => ({ name, versions: ["1.0"], kinds: [], roles: null, peons: [worker(`a peon with ${name}`)], ...changes });

describe("what the form guesses", () => {
    // Narrow roles before the wide one, as a plugin lists them.
    const roles = [role("vae", ["*vae*"], false), role("encoder", ["*encoder*", "encoders/*"], false), role("weights", ["*.safetensors", "*.gguf"])];

    it("names a model after its repository or its file, as a name the server takes", () => {
        expect(nameFromRepo("my-org/My-Image-Model")).toBe("My-Image-Model".toLowerCase());
        expect(nameFromRepo("my-org/my-model-v1.5")).toBe("my-model-v1.5");
        expect(nameFromFile("weights/my-model.safetensors")).toBe("my-model");
        for (const typed of ["My Image Model.gguf", "__weird (name)!!.bin", "a".repeat(150), "-.-start.bin"]) {
            const name = nameFromFile(typed);
            expect([typed, modelNamePattern.test(name), name === name.toLowerCase()]).toEqual([typed, true, true]);
        }
        expect(modelName("!!!")).toBe("");
    });

    it("matches a pattern against a file's name, or against its path when the pattern holds a slash, whatever the case", () => {
        expect(matches("*vae*", "folder/My_VAE.safetensors")).toBe(true);
        expect(matches("vae/*", "vae/model.safetensors")).toBe(true);
        expect(matches("vae/*", "model.safetensors")).toBe(false);
        expect(matches("*.gguf", "folder.gguf/model.bin")).toBe(false);
        expect([matches("model-?.gguf", "model-1.gguf"), matches("model-?.gguf", "model-12.gguf")]).toEqual([true, false]);
        expect([matches("a+b(1).bin", "a+b(1).bin"), matches("a.bin", "axbin")]).toEqual([true, false]);
    });

    it("takes a file to play the first role, in the plugin's order, that recognises it", () => {
        expect(roleFor("my_vae.safetensors", roles)).toBe(roles[0]);
        expect(roleFor("encoders/model.safetensors", roles)).toBe(roles[1]);
        expect(roleFor("model.gguf", roles)).toBe(roles[2]);
        expect(roleFor("README.md", roles)).toBeNull();
    });

    it("guesses the role of each file whose role the plugin doesn't know, and leaves the others", () => {
        const kept = { role: "anything", origin: { from: "version", version: 1, file: { role: "anything", sha256: sha(1), size: 1, url: null, path: null } } } satisfies FileRow;
        const rows = [hubRow("my_vae.safetensors"), hubRow("model.gguf", "encoder"), hubRow("README.md"), hubRow("other.gguf", "a role of its own"), kept];
        expect(guessRoles(rows, roles).map((row) => row.role)).toEqual(["vae", "encoder", "", "weights", "anything"]);
    });

    it("proposes the one file a role recognises, offers a pick where it recognises several, and leaves the rest", () => {
        const files = ["README.md", "model-q4.gguf", "model-q8.gguf", "vae.safetensors", "text_encoder.safetensors"].map((path) => ({ path }));
        const [readme, small, big, vae, encoder] = files;
        expect(proposal(files, roles, new Set())).toEqual({ chosen: [{ role: roles[0], file: vae }, { role: roles[1], file: encoder }], choices: [{ role: roles[2], files: [small, big] }], others: [readme] });
        expect(proposal(files, roles, new Set(["vae", "weights"]))).toEqual({ chosen: [{ role: roles[1], file: encoder }], choices: [], others: [readme, small, big, vae] });
    });

    it("chooses, of several files a role recognises, the one in the folder of a file already picked, if only one is there", () => {
        const sizes = ["", "q4/", "q8/"];
        const files = sizes.flatMap((folder) => [`${folder}model.gguf`, `${folder}vae.safetensors`]).map((path) => ({ path }));
        const [weights, vae] = [roles[2]!, roles[0]!];
        for (const folder of sizes) {
            const picked = files.find((file) => file.path === `${folder}model.gguf`)!;
            expect(proposal(files, roles, new Set([weights.role]), [picked.path]).chosen).toEqual([{ role: vae, file: files.find((file) => file.path === `${folder}vae.safetensors`) }]);
        }
        expect(proposal(files, roles, new Set(), []).choices.map((choice) => choice.files.length)).toEqual([sizes.length, sizes.length]);
        expect(proposal([...files, { path: "q4/vae-fp16.safetensors" }], roles, new Set([weights.role]), ["q4/model.gguf"]).chosen).toEqual([]);
        expect([folderOf("q4/more/model.gguf"), folderOf("model.gguf")]).toEqual(["q4/more", ""]);
    });

    it("says how well a plugin fits files: whether they hold all it needs, and how many of its roles they fill", () => {
        expect(fit(roles, ["model.gguf", "vae.safetensors"])).toEqual({ complete: true, filled: 2 });
        expect(fit(roles, ["vae.safetensors"])).toEqual({ complete: false, filled: 1 });
        expect(fit(null, ["model.gguf"])).toBeNull();
    });

    it("chooses the plugin only when one fits better than the others, and otherwise leaves the choice to the person", () => {
        const images = choiceOf("my-image-plugin", { kinds: ["image.generate"], roles: [role("weights", ["*.safetensors"])] });
        const text = choiceOf("my-text-plugin", { kinds: ["llm.chat"], roles: [role("model", ["*.gguf"])] });
        const named = choiceOf("a-plugin-no-peon-runs", { peons: [] });
        expect(choosePlugin([images], { kinds: [], paths: [] })).toBe(images);
        expect(choosePlugin([named, images], { kinds: [], paths: [] })).toBe(images);
        expect(choosePlugin([images, text], { kinds: ["llm.chat"], paths: [] })).toBe(text);
        expect(choosePlugin([images, text], { kinds: [], paths: ["README.md", "model.gguf"] })).toBe(text);
        expect(choosePlugin([images, text], { kinds: [], paths: ["model.bin"] })).toBeNull();
        expect(choosePlugin([], { kinds: ["llm.chat"], paths: ["model.gguf"] })).toBeNull();
    });

    it("gives a model the kinds of its plugin's that the hints name, or else all of them", () => {
        const plugin = choiceOf("my-image-plugin", { kinds: ["image.generate", "image.edit"] });
        expect(kindsFor(plugin, ["image.edit", "llm.chat"])).toEqual(["image.edit"]);
        expect(kindsFor(plugin, ["llm.chat"])).toEqual(plugin.kinds);
    });

    it("fills in what was guessed, and never what the person typed", () => {
        const typed = { ...emptyDraft("my-own-name"), licence: "an old guess" };
        const filled = fillDraft(typed, new Set(["name"]), { name: "a guessed name", licence: "a new guess", plugin: null, source: "a source" });
        expect([filled.name, filled.licence, filled.plugin, filled.source]).toEqual([typed.name, "a new guess", typed.plugin, "a source"]);
    });

    it("names a model of files from this computer after the file the plugin needs first, or else the biggest", () => {
        const rows = [hubRow("big.bin", "", 300), hubRow("my_vae.safetensors", "vae", 20), hubRow("weights.safetensors", "weights", 100)];
        expect(mainPath(rows, roles)).toBe("weights.safetensors");
        expect(mainPath(rows, null)).toBe("big.bin");
        expect(mainPath([], roles)).toBeNull();
    });

    it("keeps a version back while it lacks a file its plugin needs, and says which", () => {
        const optional = role("vae", ["*vae*"], false);
        const needed = [role("weights", ["*.gguf"]), role("encoder", ["*encoder*"])];
        const draft = { ...draftFrom(version()), files: [hubRow("model.gguf", "weights")] };
        const { request, problems } = versionRequest(draft, [optional, ...needed]);
        expect([request, problems.map((problem) => problem.missing)]).toEqual([null, [needed[1]]]);
        expect(missingRoles(draft.files, [optional, ...needed])).toEqual([needed[1]]);
        expect(versionRequest(draft, [optional, needed[0]!]).problems).toEqual([]);
        expect(versionRequest(draft).problems).toEqual([]);
    });
});
