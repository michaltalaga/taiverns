// Adding a model version from the dashboard (DESIGN.md, "Adding a model"): the form as typed, checked as the server
// checks it (server/src/validate.ts, parseAddModelVersion), and turned into the request; a version to start from; and
// what the tAIvern's peons hold of each version, as its board says.

import type { AddModelVersionRequest, Model, ModelFile, ModelRef, ModelVersion, Requirements, Sha256, WorkerStatus } from "@taiverns/shared";
import { modelNamePattern } from "@taiverns/shared";
import type { HubModel } from "./hub";
import type { LocalFile } from "./local-file";

/** Where a file of the version comes from: an earlier version, the hub, or this computer. */
export type FileOrigin = { from: "version"; version: number; file: ModelFile } | { from: "hub"; model: HubModel; path: string; file: ModelFile } | { from: "disk"; local: LocalFile };

/** A file on the form: the role it plays for the plugin, as typed, and where it comes from. */
export interface FileRow {
    role: string;
    origin: FileOrigin;
}

/** The form, as typed. Lists (kinds, GPU backends) are typed with commas or spaces between. */
export interface VersionDraft {
    name: string;
    plugin: string;
    pluginVersion: string;
    kinds: string;
    gpu: string;
    vramGb: string;
    ramGb: string;
    licence: string;
    /** JSON, or empty for none. */
    defaults: string;
    source: string;
    files: FileRow[];
}

export type DraftField = Exclude<keyof VersionDraft, "files"> | "files";

/** What keeps the version from being added: the field, or the file, it is about. `pending` when it goes away by waiting, as while a file is hashed. */
export interface Problem {
    field: DraftField;
    row: FileRow | null;
    message: string;
    pending: boolean;
}

/** The server's limits (server/src/validate.ts), for what the form can check before it sends. */
export const limits = { files: 100, role: 100, text: 200, pluginVersion: 50, source: 1000, defaults: 100_000 } as const;

export function emptyDraft(name = ""): VersionDraft {
    return { name, plugin: "", pluginVersion: "", kinds: "", gpu: "", vramGb: "", ramGb: "", licence: "", defaults: "", source: "", files: [] };
}

/** A draft that starts as a version is: its plugin, kinds, needs, licence, defaults and source, and its files as they are, which the form can then replace. */
export function draftFrom(version: ModelVersion): VersionDraft {
    const needs = version.requirements;
    return {
        name: version.name,
        plugin: version.plugin,
        pluginVersion: version.pluginVersion ?? "",
        kinds: version.kinds.join(", "),
        gpu: needs.gpu?.join(", ") ?? "",
        vramGb: needs.vramGb === undefined ? "" : String(needs.vramGb),
        ramGb: needs.ramGb === undefined ? "" : String(needs.ramGb),
        licence: version.licence ?? "",
        defaults: version.defaults === null ? "" : JSON.stringify(version.defaults, null, 2),
        source: version.source ?? "",
        files: version.files.map((file) => ({ role: file.role, origin: { from: "version", version: version.version, file } })),
    };
}

/** A list as typed, split at commas and spaces, each item once. */
export function splitList(text: string): string[] {
    return [...new Set(text.split(/[\s,]+/).filter((item) => item !== ""))];
}

/** A row's file as the version names it: null `sha256` while it isn't hashed yet. A file from this computer has no URL: it goes to the tAIvern's store. */
export function rowFile(row: FileRow): { sha256: Sha256 | null; size: number; url: string | null } {
    const origin = row.origin;
    if (origin.from === "disk") return { sha256: origin.local.sha256, size: origin.local.size, url: null };
    return { sha256: origin.file.sha256, size: origin.file.size, url: origin.file.url };
}

/** The request the draft makes, or what keeps it from being sent. */
export function versionRequest(draft: VersionDraft): { request: AddModelVersionRequest | null; problems: Problem[] } {
    const problems: Problem[] = [];
    const problem = (field: DraftField, message: string, row: FileRow | null = null, pending = false) => problems.push({ field, row, message, pending });
    const text = (field: "plugin" | "pluginVersion" | "licence" | "source", max: number, missing: string | null = null): string | null => {
        const value = draft[field].trim();
        if (value === "") {
            if (missing !== null) problem(field, missing);
            return null;
        }
        if (value.length > max) problem(field, `At most ${max} characters.`);
        return value;
    };

    const name = draft.name.trim();
    if (name === "") problem("name", "Give the model a name.");
    else if (!modelNamePattern.test(name)) problem("name", "Letters, digits, dots, dashes and underscores, starting with a letter or a digit, at most 100 of them.");

    const plugin = text("plugin", limits.text, "Name the plugin that runs it.");
    const pluginVersion = text("pluginVersion", limits.pluginVersion);
    const licence = text("licence", limits.text);
    const source = text("source", limits.source);

    const kinds = splitList(draft.kinds);
    if (kinds.length === 0) problem("kinds", "Name at least one kind of quest, such as image.generate.");
    if (kinds.some((kind) => kind.length > limits.text)) problem("kinds", `A kind may be at most ${limits.text} characters.`);

    const requirements: Requirements = {};
    const gpu = splitList(draft.gpu);
    if (gpu.length > 0) requirements.gpu = gpu;
    for (const field of ["vramGb", "ramGb"] as const) {
        const typed = draft[field].trim();
        if (typed === "") continue;
        const value = Number(typed);
        if (!Number.isFinite(value) || value < 0) problem(field, "A number of GB, 0 or more.");
        else requirements[field] = value;
    }

    let defaults: AddModelVersionRequest["defaults"] = null;
    if (draft.defaults.trim() !== "") {
        try {
            defaults = JSON.parse(draft.defaults);
            if (JSON.stringify(defaults).length > limits.defaults) problem("defaults", `At most ${limits.defaults} characters of JSON.`);
        } catch (error) {
            problem("defaults", `This isn't JSON: ${error instanceof Error ? error.message : String(error)}`);
        }
    }

    if (draft.files.length === 0) problem("files", "Add the model's files.");
    if (draft.files.length > limits.files) problem("files", `At most ${limits.files} files.`);
    const roles = new Map<string, number>();
    for (const row of draft.files) roles.set(row.role.trim(), (roles.get(row.role.trim()) ?? 0) + 1);
    const files: AddModelVersionRequest["files"] = [];
    for (const row of draft.files) {
        const role = row.role.trim();
        if (role === "") problem("files", "Say what this file is to the plugin, such as diffusion or vae.", row);
        else if (role.length > limits.role) problem("files", `A role may be at most ${limits.role} characters.`, row);
        else if (roles.get(role)! > 1) problem("files", `Another file has the role ${role} too: each file plays its own.`, row);
        const file = rowFile(row);
        if (file.sha256 === null) {
            const error = row.origin.from === "disk" ? row.origin.local.error : null;
            if (error !== null) problem("files", `It couldn't be hashed: ${error.message}`, row);
            else problem("files", "It is still being hashed.", row, true);
        } else {
            files.push({ role, sha256: file.sha256, size: file.size, url: file.url });
        }
    }

    if (problems.length > 0) return { request: null, problems };
    return { request: { plugin: plugin!, pluginVersion, kinds, files, requirements, licence, defaults, source }, problems };
}

/** The files a draft needs sent to the tAIvern's store first: those from this computer. */
export function localFiles(draft: VersionDraft): LocalFile[] {
    return draft.files.flatMap((row) => (row.origin.from === "disk" ? [row.origin.local] : []));
}

/** The tAIvern's peons that hold a version, by what each last reported: with its files loaded, or all of them in its cache. */
export function holders(workers: readonly WorkerStatus[], version: ModelRef): { loaded: WorkerStatus[]; onDisk: WorkerStatus[] } {
    const same = (ref: ModelRef | null) => ref !== null && ref.name === version.name && ref.version === version.version;
    const loaded = workers.filter((worker) => same(worker.loadedModel));
    return { loaded, onDisk: workers.filter((worker) => !loaded.includes(worker) && worker.modelsOnDisk.some(same)) };
}

/** A plugin the form can offer: what the peons run, and what the tAIvern's models name. */
export interface PluginChoice {
    name: string;
    /** The versions peons run, newest first. */
    versions: string[];
    kinds: string[];
}

/** The plugins peons have turned on and the tAIvern's models name, each with the versions and kinds seen of it. */
export function pluginChoices(workers: readonly WorkerStatus[], models: readonly Model[]): PluginChoice[] {
    const choices = new Map<string, { versions: Set<string>; kinds: Set<string> }>();
    const choice = (name: string) => choices.get(name) ?? choices.set(name, { versions: new Set(), kinds: new Set() }).get(name)!;
    for (const plugin of workers.flatMap((worker) => worker.plugins ?? [])) {
        const seen = choice(plugin.name);
        seen.versions.add(plugin.version);
        for (const kind of plugin.kinds) seen.kinds.add(kind);
    }
    for (const model of models) for (const kind of model.current.kinds) choice(model.current.plugin).kinds.add(kind);
    return [...choices].map(([name, seen]) => ({ name, versions: [...seen.versions].sort(newestFirst), kinds: [...seen.kinds] })).sort((a, b) => a.name.localeCompare(b.name));
}

/** Dotted versions, newest first, numbers compared as numbers: "1.10" before "1.9". */
function newestFirst(a: string, b: string): number {
    return b.localeCompare(a, undefined, { numeric: true });
}

/** The roles the tAIvern's models give their files, to offer as the form's roles. */
export function roleChoices(models: readonly Model[]): string[] {
    return [...new Set(models.flatMap((model) => model.current.files.map((file) => file.role)))].sort();
}

/** The GPU backends the peons report, to offer as the form's GPU requirement. */
export function backendChoices(workers: readonly WorkerStatus[]): string[] {
    return [...new Set(workers.flatMap((worker) => worker.machine?.gpus.flatMap((gpu) => gpu.backends) ?? []))].sort();
}
