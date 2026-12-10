// Adding a model version from the dashboard (DESIGN.md, "Adding a model"): the form as typed, checked as the server
// checks it (server/api/src/validate.ts, parseAddModelVersion), and turned into the request; a version to start from; and
// what the tAIvern's peons hold of each version, as its board says.

import type { AddModelVersionRequest, Model, ModelFile, ModelRef, ModelVersion, Plugin, PluginRole, Requirements, Sha256, WorkerStatus } from "@taiverns/shared";
import { modelFilePathsProblems, modelNamePattern } from "@taiverns/shared";
import type { HubModel } from "./hub";
import type { LocalFile } from "./local-file";

/** Where a file of the version comes from: an earlier version, the hub, or this computer. */
export type FileOrigin = { from: "version"; version: number; file: ModelFile } | { from: "hub"; model: HubModel; path: string; file: ModelFile } | { from: "disk"; local: LocalFile };

/** A file on the form: the role it plays for the plugin, as typed, where it comes from, and its name as typed, when it isn't its own (`rowName`). */
export interface FileRow {
    role: string;
    origin: FileOrigin;
    path?: string;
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

/**
 * What keeps the version from being added, in plain words with how to fix it: the field, or the file, it is about, or the
 * role of a file the plugin needs that no file plays. `pending` when it goes away by waiting, as while a file is hashed.
 */
export interface Problem {
    field: DraftField;
    row: FileRow | null;
    missing: PluginRole | null;
    message: string;
    pending: boolean;
    /** Whether it is about the file's name, rather than its role or its bytes. */
    name: boolean;
}

/** The server's limits (server/api/src/validate.ts), for what the form can check before it sends. */
export const limits = { files: 100, role: 100, text: 200, pluginVersion: 50, source: 1000, defaults: 100_000 } as const;

export function emptyDraft(name = ""): VersionDraft {
    return { name, plugin: "", pluginVersion: "", kinds: "", gpu: "", vramGb: "", ramGb: "", licence: "", defaults: "", source: "", files: [] };
}

/**
 * A row's name in the version's folder on a peon, where files that find each other by name, as a network its weights, do
 * (CONTEXT.md, decision 54): as typed, else its own, its path in the repository, its name on this computer, or the one it
 * had in the earlier version; null for a file of a version that named none.
 */
export function rowName(row: FileRow): string | null {
    return row.path ?? originName(row.origin);
}

/** A file's own name, before any is typed: its path in the repository, its name on this computer, or the one it had in the earlier version. */
export function originName(origin: FileOrigin): string | null {
    return origin.from === "disk" ? origin.local.name : origin.from === "hub" ? origin.path : origin.file.path;
}

/** A row with its name as typed: its own again when nothing is. */
export function withName(row: FileRow, typed: string): FileRow {
    const { path: _, ...rest } = row;
    return typed.trim() === "" ? rest : { ...rest, path: typed };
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

/**
 * The request the draft makes, or what keeps it from being sent. `roles` are what the plugin says of its models' files,
 * when it says: a file it needs that no file plays keeps the version back, since its quests would fail.
 */
export function versionRequest(draft: VersionDraft, roles: readonly PluginRole[] | null = null): { request: AddModelVersionRequest | null; problems: Problem[] } {
    const problems: Problem[] = [];
    const problem = (field: DraftField, message: string, row: FileRow | null = null, pending = false, missing: PluginRole | null = null, name = false) => problems.push({ field, row, missing, message, pending, name });
    const text = (field: "plugin" | "pluginVersion" | "licence" | "source", max: number, missing: string | null = null): string | null => {
        const value = draft[field].trim();
        if (value === "") {
            if (missing !== null) problem(field, missing);
            return null;
        }
        if (value.length > max) problem(field, `This is ${value.length} characters long; it may be at most ${max}. Shorten it.`);
        return value;
    };

    const name = draft.name.trim();
    if (name === "") problem("name", "Give it a name: quests ask for the model by its name, such as my-image-model.");
    else if (!modelNamePattern.test(name)) problem("name", "A name holds only letters, digits, dots, dashes and underscores, starts with a letter or a digit, and is at most 100 long: write my-image-model rather than My Image Model.");

    const plugin = text("plugin", limits.text, "Choose what runs it, so that the right peons take its quests.");
    const pluginVersion = text("pluginVersion", limits.pluginVersion);
    const licence = text("licence", limits.text);
    const source = text("source", limits.source);

    const kinds = splitList(draft.kinds);
    if (kinds.length === 0) problem("kinds", "Choose at least one kind of quest it takes.");
    if (kinds.some((kind) => kind.length > limits.text)) problem("kinds", `A kind may be at most ${limits.text} characters. Shorten it.`);

    const requirements: Requirements = {};
    const gpu = splitList(draft.gpu);
    if (gpu.length > 0) requirements.gpu = gpu;
    for (const field of ["vramGb", "ramGb"] as const) {
        const typed = draft[field].trim();
        if (typed === "") continue;
        const value = Number(typed);
        if (!Number.isFinite(value) || value < 0) problem(field, "Write a number of GB, 0 or more, such as 8; or leave it empty.");
        else requirements[field] = value;
    }

    let defaults: AddModelVersionRequest["defaults"] = null;
    if (draft.defaults.trim() !== "") {
        try {
            defaults = JSON.parse(draft.defaults);
            if (JSON.stringify(defaults).length > limits.defaults) problem("defaults", `At most ${limits.defaults} characters of JSON. Shorten it.`);
        } catch (error) {
            problem("defaults", `This isn't JSON (${error instanceof Error ? error.message : String(error)}): write it as { "steps": 30 }, or leave it empty.`);
        }
    }

    if (draft.files.length === 0) problem("files", "Add its files: from Hugging Face, or from this computer.");
    if (draft.files.length > limits.files) problem("files", `At most ${limits.files} files: remove some.`);
    const playing = new Map<string, number>();
    for (const row of draft.files) playing.set(row.role.trim(), (playing.get(row.role.trim()) ?? 0) + 1);
    // A version names all its files, or none, as one made before files had names; each name is checked as the server checks it.
    const names = draft.files.map(rowName);
    const named = names.filter((name) => name !== null).length;
    const nameProblems = named === names.length ? modelFilePathsProblems(names as string[]) : names.map((name) => (name === null && named > 0 ? "Give it its name in the model's folder, such as model.safetensors: the version's other files have names, and a version names all its files or none." : null));
    const files: AddModelVersionRequest["files"] = [];
    for (const [index, row] of draft.files.entries()) {
        const nameProblem = nameProblems[index];
        if (nameProblem !== null && nameProblem !== undefined) problem("files", names[index] === null ? nameProblem : `Its name, ${names[index]}: ${nameProblem}`, row, false, null, true);
        const role = row.role.trim();
        if (role === "") problem("files", "Say what this file is, or remove it if the model doesn't need it.", row);
        else if (role.length > limits.role) problem("files", `A role may be at most ${limits.role} characters. Shorten it.`, row);
        else if (playing.get(role)! > 1) problem("files", `Another file is marked as this too: ${roleLabel(role, roles)}. Say what this one is, or remove one of them.`, row);
        const file = rowFile(row);
        if (file.sha256 === null) {
            const error = row.origin.from === "disk" ? row.origin.local.error : null;
            if (error !== null) problem("files", `It couldn't be read (${error.message}). Try again, or choose the file again.`, row);
            else problem("files", "It is still being read.", row, true);
        } else {
            files.push({ role, sha256: file.sha256, size: file.size, url: file.url, path: named === names.length ? names[index]! : null });
        }
    }
    if (draft.files.length > 0) {
        for (const needed of missingRoles(draft.files, roles ?? [])) problem("files", `It also needs this file, which none of these is: ${roleLabel(needed.role, roles)}. Add it from Hugging Face or from this computer.`, null, false, needed);
    }

    if (problems.length > 0) return { request: null, problems };
    return { request: { plugin: plugin!, pluginVersion, kinds, files, requirements, licence, defaults, source }, problems };
}

/** The roles a plugin needs that no file on the form plays, in the plugin's order. */
export function missingRoles(rows: readonly FileRow[], roles: readonly PluginRole[]): PluginRole[] {
    const played = new Set(rows.map((row) => row.role.trim()));
    return roles.filter((role) => role.required && !played.has(role.role));
}

/** A role as people read it: what the plugin says of it, or the role itself where it says nothing. */
export function roleLabel(role: string, roles: readonly PluginRole[] | null): string {
    const described = roles?.find((known) => known.role === role);
    return described === undefined ? role : `${described.about.replace(/\.$/, "")} (${role})`;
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
    /** What the plugin says of its models' files, as its newest version on a peon says it; null when no peon's says. */
    roles: PluginRole[] | null;
    /** The peons that run it, as each last said, online or not; none for a plugin only the tAIvern's models name. */
    peons: WorkerStatus[];
}

/** The plugins peons have turned on and the tAIvern's models name, each with the versions and kinds seen of it, and what its newest version says of its files. */
export function pluginChoices(workers: readonly WorkerStatus[], models: readonly Model[]): PluginChoice[] {
    const choices = new Map<string, { versions: Set<string>; kinds: Set<string>; described: Plugin | null; peons: WorkerStatus[] }>();
    const choice = (name: string) => choices.get(name) ?? choices.set(name, { versions: new Set(), kinds: new Set(), described: null, peons: [] }).get(name)!;
    for (const worker of workers) {
        for (const plugin of worker.plugins ?? []) {
            const seen = choice(plugin.name);
            seen.versions.add(plugin.version);
            for (const kind of plugin.kinds) seen.kinds.add(kind);
            if (!seen.peons.includes(worker)) seen.peons.push(worker);
            if (plugin.roles !== undefined && (seen.described === null || newestFirst(plugin.version, seen.described.version) < 0)) seen.described = plugin;
        }
    }
    for (const model of models) for (const kind of model.current.kinds) choice(model.current.plugin).kinds.add(kind);
    return [...choices]
        .map(([name, seen]) => ({ name, versions: [...seen.versions].sort(newestFirst), kinds: [...seen.kinds], roles: seen.described?.roles ?? null, peons: seen.peons }))
        .sort((a, b) => a.name.localeCompare(b.name));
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
