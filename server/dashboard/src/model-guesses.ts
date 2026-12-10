// What the form for a model guesses, so that someone who knows only where a model is can add it (DESIGN.md, "Adding a
// model"): its name from a repository's name or a file's, each file's role from what its plugin says of its files
// (CONTEXT.md, decision 39), which of the tAIvern's plugins runs it and for which kinds, and what the form fills in, never
// over what the person typed.

import type { PluginRole } from "@taiverns/shared";
import { modelNamePattern } from "@taiverns/shared";
import { type DraftField, type FileRow, type PluginChoice, rowFile, type VersionDraft } from "./model-versions";

/** A name a model can have, made of some text: lowercase, with whatever a name can't hold made a dash; "" when nothing is left. */
export function modelName(text: string): string {
    const name = text
        .toLowerCase()
        .replace(/[^a-z0-9._-]+/g, "-")
        .replace(/^[^a-z0-9]+/, "")
        .slice(0, 100)
        .replace(/[-.]+$/, "");
    return modelNamePattern.test(name) ? name : "";
}

/** The name a model from a repository gets: its own name, without the account or organisation before it. */
export function nameFromRepo(repo: string): string {
    return modelName(repo.slice(repo.lastIndexOf("/") + 1));
}

/** The name a model from a file gets: the file's name, without its extension. */
export function nameFromFile(path: string): string {
    const file = path.slice(path.lastIndexOf("/") + 1);
    const dot = file.lastIndexOf(".");
    return modelName(dot > 0 ? file.slice(0, dot) : file);
}

/** Whether a pattern of a plugin's role recognises a file: `*` any run of characters, `?` one, case ignored; a pattern without a "/" is matched against the file's name, one with a "/" against its path. */
export function matches(pattern: string, path: string): boolean {
    const subject = pattern.includes("/") ? path : path.slice(path.lastIndexOf("/") + 1);
    const source = [...pattern].map((character) => (character === "*" ? ".*" : character === "?" ? "." : character.replace(/[\\^$.|+()[\]{}]/g, "\\$&"))).join("");
    return new RegExp(`^${source}$`, "is").test(subject);
}

/** The role a plugin's description guesses for a file: the first, in the plugin's order, with a pattern that matches it. */
export function roleFor(path: string, roles: readonly PluginRole[]): PluginRole | null {
    return roles.find((role) => role.patterns.some((pattern) => matches(pattern, path))) ?? null;
}

/** The path a row's file is known by, to guess its role: its path in a repository, or its name on this computer; null for a file kept from an earlier version, whose role is known. */
export function rowPath(row: FileRow): string | null {
    const origin = row.origin;
    return origin.from === "hub" ? origin.path : origin.from === "disk" ? origin.local.name : null;
}

/** The path of the file a model is named after when its files come from this computer: the one that plays the first role the plugin needs, or else the biggest. */
export function mainPath(rows: readonly FileRow[], roles: readonly PluginRole[] | null): string | null {
    const needed = roles?.find((role) => role.required && rows.some((row) => row.role.trim() === role.role));
    const named = needed === undefined ? [...rows].sort((a, b) => rowFile(b).size - rowFile(a).size) : rows.filter((row) => row.role.trim() === needed.role);
    return named.map(rowPath).find((path) => path !== null) ?? null;
}

/** The rows with each file's role guessed from what the plugin says of its files, for each file whose role isn't one the plugin knows; the others as they are. */
export function guessRoles(rows: readonly FileRow[], roles: readonly PluginRole[]): FileRow[] {
    const known = new Set(roles.map((role) => role.role));
    return rows.map((row) => {
        const path = rowPath(row);
        if (known.has(row.role.trim()) || path === null) return row;
        const role = roleFor(path, roles);
        return role === null ? row : { ...row, role: role.role };
    });
}

/** The folder of a path in a repository: "" for one at its top. */
export function folderOf(path: string): string {
    return path.slice(0, Math.max(0, path.lastIndexOf("/")));
}

/**
 * What the form makes of a repository's files, for the roles of a plugin that no file on the form plays yet: the one
 * file a role recognises, to add; the several to pick from, for a role that recognises more (the same weights in several
 * sizes, say); and the files left over, to add by hand. The files of roles already played are left over too. Of several,
 * the one in the folder of a file of the repository already on the form (`near`), if only one is, is chosen: a repository
 * may hold the same model in several sizes, a folder for each, and once one file is picked its folder says the rest.
 */
export function proposal<F extends { path: string }>(files: readonly F[], roles: readonly PluginRole[], played: ReadonlySet<string>, near: readonly string[] = []): { chosen: { role: PluginRole; file: F }[]; choices: { role: PluginRole; files: F[] }[]; others: F[] } {
    const byRole = new Map<PluginRole, F[]>();
    const others: F[] = [];
    for (const file of files) {
        const role = roleFor(file.path, roles);
        if (role === null || played.has(role.role)) others.push(file);
        else byRole.set(role, [...(byRole.get(role) ?? []), file]);
    }
    const folders = new Set(near.map(folderOf));
    const found = roles.flatMap((role) => {
        const candidates = byRole.get(role);
        if (candidates === undefined) return [];
        const close = candidates.filter((file) => folders.has(folderOf(file.path)));
        return [{ role, files: candidates.length > 1 && close.length === 1 ? close : candidates }];
    });
    return { chosen: found.flatMap(({ role, files: [file, ...more] }) => (more.length === 0 ? [{ role, file: file! }] : [])), choices: found.filter((found) => found.files.length > 1), others };
}

/** How well a plugin's description fits files: whether they hold every file it needs, and how many of its roles they fill; null when it says nothing of its files. */
export function fit(roles: readonly PluginRole[] | null, paths: readonly string[]): { complete: boolean; filled: number } | null {
    if (roles === null) return null;
    const filled = new Set(paths.flatMap((path) => roleFor(path, roles)?.role ?? []));
    return { complete: roles.every((role) => !role.required || filled.has(role.role)), filled: filled.size };
}

/**
 * The plugin a model's files and its hints point at, when only one does; null when the person must choose. Each step
 * narrows the choices only if some are left: the plugins a peon runs, before those only the tAIvern's models name; those
 * that run a kind the hints name; those whose description finds all the files they need; and those it finds most of.
 */
export function choosePlugin(choices: readonly PluginChoice[], hints: { kinds: readonly string[]; paths: readonly string[] }): PluginChoice | null {
    let left = [...choices];
    const narrow = (keep: (choice: PluginChoice) => boolean) => {
        const kept = left.filter(keep);
        if (kept.length > 0) left = kept;
    };
    narrow((choice) => choice.peons.length > 0);
    narrow((choice) => choice.kinds.some((kind) => hints.kinds.includes(kind)));
    if (hints.paths.length > 0) {
        narrow((choice) => fit(choice.roles, hints.paths)?.complete === true);
        const most = Math.max(0, ...left.map((choice) => fit(choice.roles, hints.paths)?.filled ?? 0));
        if (most > 0) narrow((choice) => fit(choice.roles, hints.paths)?.filled === most);
    }
    return left.length === 1 ? left[0]! : null;
}

/** The kinds a model gets of its plugin's: those the hints name, if the plugin runs any of them; else all it runs. */
export function kindsFor(choice: PluginChoice, hinted: readonly string[]): string[] {
    const named = choice.kinds.filter((kind) => hinted.includes(kind));
    return named.length > 0 ? named : [...choice.kinds];
}

/** The fields the form fills in by guessing. */
export type GuessedField = Extract<DraftField, "name" | "plugin" | "kinds" | "licence" | "source">;

/** The draft with what was guessed filled in, except where the person typed: the form never writes over them. A guess of null leaves the field as it is. */
export function fillDraft(draft: VersionDraft, touched: ReadonlySet<DraftField>, guesses: Partial<Record<GuessedField, string | null>>): VersionDraft {
    const filled = { ...draft };
    for (const [field, value] of Object.entries(guesses) as [GuessedField, string | null | undefined][]) {
        if (value !== null && value !== undefined && !touched.has(field)) filled[field] = value;
    }
    return filled;
}
