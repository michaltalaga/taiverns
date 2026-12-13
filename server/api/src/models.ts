// A pool's models (DESIGN.md, "Models"; CONTEXT.md, decision 27). Each tAIvern has its own list, kept on its board, so
// that a job is resolved to a model version in the same step that posts it. A model's name is only a label, like a
// Docker tag: it points at one of the model's versions, and adding a version moves it. Versions are never changed, so
// that an old job can be replayed with exactly what it ran with. The pool's owner may remove one (CONTEXT.md, decision
// 61): it stays as a record, which no list shows and no new job runs with, and its number is never given again.

import type { Model, ModelFile, ModelRef, ModelVersion, OfferedModel, Plugin, Sha256 } from "@taiverns/shared";
import { modelNamePattern } from "@taiverns/shared";
import type { Principal } from "./auth";
import type { Clock } from "./board";
import type { BoardStore, ModelVersionRow } from "./board-store";
import { BoardError } from "./errors";
import type { NewModelVersion } from "./validate";

export class ModelCatalog {
    constructor(private readonly store: BoardStore, private readonly clock: Clock) {}

    /** Adds a version and points the name at it; returns the current version unchanged when the new one would be the same. */
    async add(principal: Principal, name: string, request: NewModelVersion): Promise<{ version: ModelVersion; created: boolean }> {
        if (!modelNamePattern.test(name)) throw new BoardError("invalid", "A model's name is letters, digits, dots, dashes and underscores, starting with a letter or a digit, at most 100 of them.");
        const stored = request.files.filter((file) => file.url === null).map((file) => file.sha256);
        if (stored.length > 0 && (await this.store.getStoreConfig()) === null) throw new BoardError("noStore", "A model's file with no url goes in the pool's store, and the pool has none: give each file a url, or have the pool's owner connect a store.");
        const missing = await this.store.missingFiles(stored);
        if (missing.length > 0) throw new BoardError("missingFiles", `Upload these files to the pool first, or give each a url: ${missing.join(", ")}.`);
        const model = await this.store.getModel(name);
        const current = model === null ? null : await this.store.getModelVersion(name, model.current);
        if (current !== null && sameContent(current, request)) return { version: versionView(current), created: false };
        const now = this.clock.now();
        const latest = await this.store.latestModelVersion(name);
        const version: ModelVersionRow = { name, version: latest + 1, ...request, accountId: principal.accountId, keyId: principal.keyId, createdAt: now };
        await this.store.insertModelVersion(version);
        await this.store.putModel({ name, current: version.version, createdAt: model?.createdAt ?? now, updatedAt: now });
        return { version: versionView(version), created: true };
    }

    async list(): Promise<Model[]> {
        const all = await this.store.listModelVersions(null);
        const models: Model[] = [];
        for (const model of await this.store.listModels()) {
            const versions = all.filter((version) => version.name === model.name);
            const current = versions.find((version) => version.version === model.current);
            if (current !== undefined) models.push({ name: model.name, current: versionView(current), versions: versions.length, createdAt: instant(model.createdAt), updatedAt: instant(model.updatedAt) });
        }
        return models;
    }

    async get(name: string): Promise<Model> {
        const model = await this.store.getModel(name);
        if (model === null) throw unknown(name);
        const versions = await this.store.listModelVersions(name);
        const current = versions.find((version) => version.version === model.current)!;
        return { name, current: versionView(current), versions: versions.length, createdAt: instant(model.createdAt), updatedAt: instant(model.updatedAt) };
    }

    async versions(name: string): Promise<ModelVersion[]> {
        const versions = await this.store.listModelVersions(name);
        if (versions.length === 0) throw unknown(name);
        return versions.map(versionView);
    }

    async version(name: string, number: number): Promise<ModelVersion> {
        const version = await this.store.getModelVersion(name, number);
        if (version === null) throw await this.noVersion("notFound", name, number);
        return versionView(version);
    }

    /** Points the name at another of its versions, such as an older one to go back to. */
    async setCurrent(name: string, number: number): Promise<Model> {
        const model = await this.store.getModel(name);
        if (model === null) throw unknown(name);
        if ((await this.store.getModelVersion(name, number)) === null) throw await this.noVersion("notFound", name, number);
        await this.store.putModel({ ...model, current: number, updatedAt: this.clock.now() });
        return this.get(name);
    }

    /**
     * Removes a version, and returns it as it was. It stays as a record: no list shows it, no new job runs with it, and
     * its number is never given again. The version the name points at goes only with the model, and none goes while an
     * open job runs with it.
     */
    async removeVersion(name: string, number: number): Promise<ModelVersion> {
        const model = await this.store.getModel(name);
        if (model === null) throw unknown(name);
        const version = await this.store.getModelVersion(name, number);
        if (version === null) throw await this.noVersion("notFound", name, number);
        if (model.current === number) throw new BoardError("conflict", `Version ${number} is the one ${name} points at: point the name at another version first, or remove the model with all its versions.`);
        await this.refuseWhileOpen(name, number);
        await this.store.removeModelVersion(name, number, this.clock.now());
        return versionView(version);
    }

    /** Removes the model with all its versions, and returns it as it was. A model added again under its name starts with the next number. */
    async remove(name: string): Promise<Model> {
        const model = await this.get(name);
        await this.refuseWhileOpen(name, null);
        await this.store.removeModel(name, this.clock.now());
        return model;
    }

    private async refuseWhileOpen(name: string, version: number | null): Promise<void> {
        const open = await this.store.countOpenJobsWith(name, version);
        if (open > 0) throw new BoardError("conflict", `${open === 1 ? "An open job runs" : `${open} open jobs run`} with ${version === null ? `a version of ${name}` : `version ${version} of ${name}`}: wait for ${open === 1 ? "it" : "them"} to end, or cancel ${open === 1 ? "it" : "them"}, first.`);
    }

    /** Why the model has no such version: it never had, or it was removed. */
    private async noVersion(code: "notFound" | "invalid", name: string, number: number): Promise<BoardError> {
        const removedAt = await this.store.modelVersionRemovedAt(name, number);
        return new BoardError(code, removedAt === null ? `The pool's model ${name} has no version ${number}.` : `The pool's model ${name} has no version ${number} any more: it was removed at ${instant(removedAt)}.`);
    }

    /** The version a job's model names: "name", the version the name points at now; or "name@N", version N. */
    async resolve(reference: string): Promise<ModelVersionRow> {
        const at = reference.lastIndexOf("@");
        const name = at < 0 ? reference : reference.slice(0, at);
        const model = await this.store.getModel(name);
        if (model === null) throw new BoardError("invalid", `The pool has no model ${name}: add it with POST /pools/{pool}/models/${name}/versions.`);
        const number = at < 0 ? model.current : Number(reference.slice(at + 1));
        if (!Number.isInteger(number)) throw new BoardError("invalid", `The pool's model ${name} has no version ${reference.slice(at + 1)}.`);
        const version = await this.store.getModelVersion(name, number);
        if (version === null) throw await this.noVersion("invalid", name, number);
        return version;
    }

    async allVersions(): Promise<ModelVersionRow[]> {
        return this.store.listModelVersions(null);
    }
}

/** What a worker gets of a job's model version: the plugin it needs and the files to fetch. */
export function offeredModel(version: ModelVersionRow): OfferedModel {
    return { name: version.name, version: version.version, plugin: version.plugin, pluginVersion: version.pluginVersion, files: version.files.map(fileView), defaults: version.defaults };
}

/** Whether a plugin runs a model version: the one it names, at that version or newer. */
export function runsVersion(plugin: Plugin, version: ModelVersionRow): boolean {
    return plugin.name === version.plugin && (version.pluginVersion === null || compareVersions(plugin.version, version.pluginVersion) >= 0);
}

/** Compares dotted versions part by part, numbers as numbers: "1.10" is newer than "1.9", and "1.2" the same as "1.2.0". */
export function compareVersions(a: string, b: string): number {
    const left = a.split(/[.+-]/);
    const right = b.split(/[.+-]/);
    for (let index = 0; index < Math.max(left.length, right.length); index++) {
        const x = left[index] ?? "0";
        const y = right[index] ?? "0";
        const difference = /^\d+$/.test(x) && /^\d+$/.test(y) ? Number(x) - Number(y) : x.localeCompare(y);
        if (difference !== 0) return Math.sign(difference);
    }
    return 0;
}

/** Whether a set of files is exactly a version's. */
export function hasExactly(files: readonly Sha256[], version: ModelVersionRow): boolean {
    const own = new Set(version.files.map((file) => file.sha256));
    return own.size > 0 && files.length === own.size && files.every((sha256) => own.has(sha256));
}

/** Whether a set of files holds all of a version's. */
export function holdsAll(files: ReadonlySet<Sha256>, version: ModelVersionRow): boolean {
    return version.files.every((file) => files.has(file.sha256));
}

/** The pool's model versions a worker has loaded and on disk, as far as its files say. Versions come newest first, so a set of files shared by several versions names the newest. */
export function modelsOf(versions: readonly ModelVersionRow[], loadedFiles: readonly Sha256[], filesOnDisk: readonly Sha256[]): { loaded: ModelRef | null; onDisk: ModelRef[] } {
    const loaded = versions.find((version) => hasExactly(loadedFiles, version));
    const disk = new Set(filesOnDisk);
    return { loaded: loaded === undefined ? null : ref(loaded), onDisk: versions.filter((version) => version.files.length > 0 && holdsAll(disk, version)).map(ref) };
}

export function versionView(version: ModelVersionRow): ModelVersion {
    return { ...version, files: version.files.map(fileView), createdAt: instant(version.createdAt) };
}

/** A version's file as callers see it: with its path, null in a version added before files had names, whose rows have none. */
function fileView(file: ModelFile): ModelFile {
    return { role: file.role, sha256: file.sha256, size: file.size, url: file.url, path: file.path ?? null };
}

function ref(version: ModelVersionRow): ModelRef {
    return { name: version.name, version: version.version };
}

function sameContent(version: ModelVersionRow, request: NewModelVersion): boolean {
    const content = (value: NewModelVersion) => JSON.stringify([value.plugin, value.pluginVersion, value.kinds, value.files.map(fileView), value.requirements, value.licence, value.defaults, value.source]);
    return content(version) === content(request);
}

function unknown(name: string): BoardError {
    return new BoardError("notFound", `The pool has no model ${name}.`);
}

function instant(milliseconds: number): string {
    return new Date(milliseconds).toISOString();
}
