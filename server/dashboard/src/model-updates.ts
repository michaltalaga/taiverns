// What a model's files are, in the words of where they came from, and what they could be updated to (DESIGN.md, "Updating
// a model"; CONTEXT.md, decision 92): a file's URL on the hub names its repository, its commit and its path there, and its
// name says how far it is compressed. From the repository as it is now come the same file, newer, and the same model in
// bigger files, which lose less, and which of those should fit the GPUs of the tAIvern's peons.

import type { Gpu, ModelFile, ModelVersion, PluginRole, WorkerStatus } from "@taiverns/shared";
import { type HubFile, type HubModel, hubSource, publicHub, sourceRepo } from "./hub";
import { roleFor } from "./model-guesses";
import { type DraftField, type FileOrigin, type FileRow, rowFile, type VersionDraft } from "./model-versions";

/** Where on the hub a file is: a path in a repository at a commit. */
export interface HubPlace {
    repo: string;
    commit: string;
    path: string;
}

/** Where on the hub a file's URL points; null for a file from anywhere else. */
export function hubPlace(url: string | null, hub = publicHub): HubPlace | null {
    if (url === null || !url.startsWith(hub)) return null;
    const match = /^([^/]+\/[^/]+)\/resolve\/([^/]+)\/([^?#]+)/.exec(url.slice(hub.length));
    if (match === null) return null;
    try {
        return { repo: match[1]!, commit: match[2]!, path: match[3]!.split("/").map(decodeURIComponent).join("/") };
    } catch {
        return null;
    }
}

/** What a file is called: its path in the repository it came from, or its name in the version; null for one with neither. */
export const nameOf = (file: ModelFile): string | null => hubPlace(file.url)?.path ?? file.path;

/** The repositories a version's files came from, each once. */
export function reposOf(version: ModelVersion): string[] {
    return [...new Set(version.files.flatMap((file) => hubPlace(file.url)?.repo ?? []))];
}

/** How the numbers of a model are kept in a file, as its name says: the tag ("Q8_0"), and the bits each number takes. */
export interface Precision {
    tag: string;
    bits: number;
}

/** From this many bits on, a file holds a model as it was made: more only makes it bigger. */
const fullBits = 16;

/** The tags of a precision in a file's path: GGUF's and ONNX's (Q4_K_M, IQ3_XS, UD-Q5_K_XL, q4f16, int8), and the numbers' own (BF16, fp16, fp8_scaled). */
const precisionTags = /(?<=^|[-_./])(?:(?:ud-)?i?q(\d)(?:f16|_(?:\d|k(?:_(?:xxs|xs|s|m|l|xl))?|xxs|xs|s|m|l|xl|nl))?|(?:bf|f)(16|32)|fp(4|8|16|32)(?:_(?:scaled|e4m3fn))*|u?int(4|8))(?=$|[-_./])/gi;

/** How a file's path says its numbers are kept: by the last tag in it; null when it doesn't say. */
export function precisionOf(path: string): Precision | null {
    const match = [...path.matchAll(precisionTags)].at(-1);
    return match === undefined ? null : { tag: match[0], bits: Number(match.slice(1).find((bits) => bits !== undefined)) };
}

/** What a precision means for what the model makes, in plain words. */
export function precisionWords({ bits }: Precision): string {
    if (bits >= fullBits) return "full quality";
    if (bits >= 8) return `compressed to ${bits} bits, nearly full quality`;
    if (bits >= 5) return `compressed to ${bits} bits, a little lower quality`;
    return `compressed to ${bits} bits, lower quality`;
}

/** What a path is but for its precision: files alike in it hold the same model, compressed more or less. */
const withoutPrecision = (path: string) => path.toLowerCase().replace(precisionTags, "*");

/**
 * The GPU a peon's engines run on, as it chooses one (EngineChooser.GpuFor, in the worker): NVIDIA's, else the first it lists. Any other
 * says nothing of what fits, least of all a processor's own graphics, which count the machine's RAM as GPU memory.
 */
const engineGpu = (gpus: readonly Gpu[]) => gpus.find((gpu) => gpu.backends.includes("cuda")) ?? gpus[0];

/** The most memory a GPU has of those the peons' engines run on, among the peons that run a plugin, as each last said; null when none has said, or has one. */
export function mostVramGb(workers: readonly WorkerStatus[], plugin: string): number | null {
    const gpus = workers.filter((worker) => worker.plugins?.some((known) => known.name === plugin)).flatMap((worker) => engineGpu(worker.machine?.gpus ?? []) ?? []);
    return gpus.length === 0 ? null : Math.max(...gpus.map((gpu) => gpu.vramTotalGb));
}

const bytesPerVramGb = 1024 ** 3;

/** How much of a GPU's memory one file of a model may fill: the rest is for the model's work, and for what else is on the GPU. An estimate, since only the engine knows. */
const vramShareOfAFile = 0.75;

/** Whether a file should fit a GPU with this much memory; null where no GPU is known. */
export function shouldFit(size: number, vramGb: number | null): boolean | null {
    return vramGb === null ? null : size <= vramGb * bytesPerVramGb * vramShareOfAFile;
}

/** A file of a repository that could take the place of one a version has. */
export interface FileChoice {
    model: HubModel;
    file: HubFile;
}

/** A file better than the one a version has: changed since in its repository, or the same model in a bigger file that should fit. */
export interface BetterFile extends FileChoice {
    current: ModelFile;
    /** Where the version has its file from. */
    place: HubPlace;
    why: "newer" | "bigger";
}

/** Whether the repository's file isn't the one the version has: by its hash, or by its size where the hub doesn't know the hash. */
const differs = (file: HubFile, current: ModelFile) => (file.sha256 === null ? file.size !== current.size : file.sha256 !== current.sha256);

/**
 * The file better than one a version has, in the file's own repository as it is now: of the same model, its name the
 * same but for its precision, the biggest that should fit, up to the precision the model was made in; or else the same
 * file, where it has changed since. Null when the version has the best already, or when the file isn't from there.
 */
export function betterFile(current: ModelFile, model: HubModel, vramGb: number | null): BetterFile | null {
    const place = hubPlace(current.url);
    if (place === null || place.repo !== model.repo) return null;
    const bits = precisionOf(place.path)?.bits ?? fullBits;
    const bigger = model.files
        .filter((file) => file.size > current.size && withoutPrecision(file.path) === withoutPrecision(place.path) && shouldFit(file.size, vramGb) === true)
        .filter((file) => bits < fullBits && (precisionOf(file.path)?.bits ?? Infinity) <= fullBits)
        .sort((a, b) => b.size - a.size)[0];
    if (bigger !== undefined) return { current, place, model, file: bigger, why: "bigger" };
    const same = model.files.find((file) => file.path === place.path);
    return same !== undefined && differs(same, current) ? { current, place, model, file: same, why: "newer" } : null;
}

/** The better files of a version's, each in its own repository, of those read. */
export function betterFiles(version: ModelVersion, models: readonly HubModel[], vramGb: number | null): BetterFile[] {
    return version.files.flatMap((file) => models.map((model) => betterFile(file, model, vramGb)).find((better) => better !== null) ?? []);
}

/**
 * The files of the repositories read that could take a file's place, the biggest first: those its plugin takes for the
 * same role, and the same model at another precision. The file itself is one only where it has changed since.
 */
export function fileChoices(current: ModelFile, models: readonly HubModel[], roles: readonly PluginRole[] | null): FileChoice[] {
    const place = hubPlace(current.url);
    return models
        .flatMap((model) =>
            model.files
                .filter((file) => differs(file, current))
                .filter((file) => (roles !== null && roleFor(file.path, roles)?.role === current.role) || (place?.repo === model.repo && withoutPrecision(file.path) === withoutPrecision(place.path)))
                .map((file) => ({ model, file }))
        )
        .sort((a, b) => b.file.size - a.file.size);
}

/** What a version is, by its main file, the first its plugin needs, or else the biggest: the repository's name and the file's precision, or the file's name where it isn't from the hub; null for a file with no name. */
export function versionIs(version: ModelVersion, roles: readonly PluginRole[] | null): string | null {
    const needed = roles?.find((role) => role.required && version.files.some((file) => file.role === role.role))?.role;
    const main = version.files.find((file) => file.role === needed) ?? [...version.files].sort((a, b) => b.size - a.size)[0];
    if (main === undefined) return null;
    const place = hubPlace(main.url);
    const path = nameOf(main);
    if (path === null) return null;
    const precision = precisionOf(path);
    const name = place === null ? path.slice(path.lastIndexOf("/") + 1) : place.repo.slice(place.repo.indexOf("/") + 1);
    return place === null || precision === null ? name : `${name}, ${precision.tag}`;
}

/** Whether a row still holds the file the version has. */
export const unchanged = (now: ModelFile, after: FileRow) => rowFile(after).sha256 === now.sha256;

/** The files of a version that an update as drafted takes away: those whose role no file plays any more. */
export function filesGone(base: ModelVersion, rows: readonly FileRow[]): ModelFile[] {
    return base.files.filter((file) => !rows.some((row) => row.role.trim() === file.role));
}

/** The bytes a peon that holds the version downloads for an update as drafted: those of the files the version hasn't. */
export function bytesToFetch(base: ModelVersion, rows: readonly FileRow[]): number {
    const has = new Set(base.files.map((file) => file.sha256));
    const wanted = new Map(rows.map((row) => rowFile(row)).flatMap((file) => (file.sha256 === null || has.has(file.sha256) ? [] : [[file.sha256, file.size] as const])));
    return [...wanted.values()].reduce((sum, size) => sum + size, 0);
}

/**
 * The rows with a file put in another's place, in the same role. It is named by its own path, unless the file before it
 * had a name of its own, which other files may look for. A version names all its files or none, so files kept from a
 * version made before files had names get theirs, their paths in their repositories.
 */
export function withFile(rows: readonly FileRow[], old: FileOrigin, origin: FileOrigin): FileRow[] {
    return rows.map((row) => {
        if (row.origin !== old) return origin.from === "version" ? row : named(row);
        const given = row.path ?? (old.from === "version" && old.file.path !== hubPlace(old.file.url)?.path ? old.file.path : null);
        return given === null || origin.from === "version" ? { role: row.role, origin } : { role: row.role, origin, path: given };
    });
}

function named(row: FileRow): FileRow {
    if (row.path !== undefined || row.origin.from !== "version" || row.origin.file.path !== null) return row;
    const path = hubPlace(row.origin.file.url)?.path;
    return path === undefined ? row : { ...row, path };
}

/** The fields of an update's draft that follow its files, until the person types in them. */
export type FollowingField = "source" | "licence" | "vramGb";

/**
 * The repository an update's files make its source: the version's own, at the commit its files are now taken at; or, once
 * no file is left from where the version came, that of the biggest new file. Null while its source stays as it was.
 */
function newSource(base: ModelVersion, rows: readonly FileRow[]): HubModel | null {
    const taken = rows.flatMap(({ origin }) => (origin.from === "hub" ? [origin] : [])).sort((a, b) => b.file.size - a.file.size);
    const before = sourceRepo(base.source);
    const same = taken.find((origin) => origin.model.repo === before);
    if (same !== undefined) return same.model;
    const keeps = rows.some(({ origin }) => origin.from === "version" && (before === null || hubPlace(origin.file.url)?.repo === before));
    return keeps ? null : (taken[0]?.model ?? null);
}

/** The GPU memory a version needs once its files are these: as much more as they have grown by, never past what the peons have. */
function vramAfter(base: ModelVersion, rows: readonly FileRow[], most: number | null): string {
    const needs = base.requirements.vramGb;
    if (needs === undefined) return "";
    const grown = rows.reduce((sum, row) => sum + rowFile(row).size, 0) - base.files.reduce((sum, file) => sum + file.size, 0);
    if (grown <= 0) return String(needs);
    return String(Math.max(needs, Math.min(Math.ceil(needs + grown / bytesPerVramGb), most === null ? Infinity : Math.floor(most))));
}

/** The draft of an update with what follows from its files, but where the person typed: its source, its licence, which changes only with the repository, and the GPU memory it needs. */
export function followFiles(draft: VersionDraft, base: ModelVersion, touched: ReadonlySet<DraftField>, vramGb: number | null): VersionDraft {
    const source = newSource(base, draft.files);
    const moved = source !== null && source.repo !== sourceRepo(base.source);
    const follows = {
        source: source === null ? (base.source ?? "") : hubSource(source),
        licence: (moved ? source.licence : base.licence) ?? "",
        vramGb: vramAfter(base, draft.files, vramGb),
    };
    const next = { ...draft };
    for (const field of ["source", "licence", "vramGb"] as const) if (!touched.has(field)) next[field] = follows[field];
    return next;
}

/** What is known of better files for a version: still being asked; not to be known, as none of its files are from the hub; not read, and why; some; or none, as it has the best already. */
export type UpdateState = { state: "checking" } | { state: "unknown" } | { state: "failed"; error: Error } | { state: "better"; files: BetterFile[] } | { state: "best" };

/** What is known of better files for a version, from its repositories as read so far: each one, or why it couldn't be read. */
export function updateState(version: ModelVersion, reads: ReadonlyMap<string, HubModel | Error>, vramGb: number | null): UpdateState {
    const repos = reposOf(version);
    if (repos.length === 0) return { state: "unknown" };
    if (repos.some((repo) => !reads.has(repo))) return { state: "checking" };
    const answers = repos.map((repo) => reads.get(repo)!);
    const files = betterFiles(version, answers.flatMap((answer) => (answer instanceof Error ? [] : [answer])), vramGb);
    if (files.length > 0) return { state: "better", files };
    const failed = answers.find((answer) => answer instanceof Error);
    return failed === undefined ? { state: "best" } : { state: "failed", error: failed };
}
