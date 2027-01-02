// Reading a model on the Hugging Face hub, as `taiverns model add-hf` does (DESIGN.md, "Adding a model"; the .NET client's
// HuggingFace.cs): its files' sha256 and sizes from the hub's metadata, at a revision pinned to its commit, without
// downloading the weights. The hub keeps big files in Git LFS, whose pointer carries the file's sha256; a small file kept
// in Git has only a Git hash, so it is downloaded and hashed. The hub answers pages of other sites (CORS), with a token
// too, so the browser reads it directly: nothing goes through the server.

import type { Sha256 } from "@taiverns/shared";
import { hashBlob } from "./sha256";

export const publicHub = "https://huggingface.co/";

/** A file kept in Git rather than LFS is downloaded to hash it, up to this size: the .NET client's limit. */
export const maxHashedBytes = 50 * 1024 * 1024;

/** A repository on the hub, at one commit. */
export interface HubModel {
    repo: string;
    /** The revision asked for: a branch, a tag or a commit. */
    revision: string;
    commit: string;
    /** When the commit was made; null when the hub doesn't say. */
    updatedAt: string | null;
    licence: string | null;
    files: HubFile[];
    /** Whether the hub asks people to accept terms before they download, so that peons need a token for it too. */
    gated: boolean;
    /** What the model card says the model does, in the hub's words ("text-to-image"); null when it doesn't say. */
    task: string | null;
    /** The folder of the repository whose files alone were read, as an address named it ("…/tree/main/q4"); absent for the whole repository. */
    folder?: string;
}

/** A file of a repository: its path and size, and its sha256 when the hub knows it (a file in LFS). */
export interface HubFile {
    path: string;
    size: number;
    sha256: Sha256 | null;
}

/**
 * What someone typed to name a repository: "my-org/my-model", or its page's address, maybe at a revision ("…/tree/v1"),
 * maybe of one of its folders ("…/tree/main/q4"): a repository may hold the same model several times, a folder for each.
 */
export function parseRepo(typed: string): { repo: string; revision: string | null; folder: string | null } | null {
    let text = typed.trim();
    if (/^https?:\/\//i.test(text)) {
        let url: URL;
        try {
            url = new URL(text);
        } catch {
            return null;
        }
        if (url.host !== new URL(publicHub).host) return null;
        text = url.pathname.replace(/^\/+/, "").replace(/^models\//, "");
    }
    const parts = text.split("/").filter((part) => part !== "");
    if (parts.length < 2 || !parts.slice(0, 2).every((part) => /^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(part))) return null;
    const repo = `${parts[0]}/${parts[1]}`;
    if (parts.length >= 4 && parts[2] === "tree") return { repo, revision: decodeURIComponent(parts[3]!), folder: parts.length > 4 ? parts.slice(4).map(decodeURIComponent).join("/") : null };
    if (parts.length >= 4 && (parts[2] === "blob" || parts[2] === "resolve")) return { repo, revision: decodeURIComponent(parts[3]!), folder: null };
    return parts.length === 2 ? { repo, revision: null, folder: null } : null;
}

/** The repository with only the files in one of its folders, and in the folders within it. */
export function inFolder(model: HubModel, folder: string): HubModel {
    const files = model.files.filter((file) => file.path.startsWith(`${folder}/`));
    if (files.length === 0) throw new Error(`${model.repo} has no folder ${folder} at ${model.revision}, or nothing in it.`);
    return { ...model, files, folder };
}

/** Escapes a path segment as .NET's Uri.EscapeDataString does, so that the URLs are the ones `taiverns model add-hf` makes. */
function escapeDataString(segment: string): string {
    return encodeURIComponent(segment).replace(/[!'()*]/g, (character) => `%${character.charCodeAt(0).toString(16).toUpperCase()}`);
}

/** The metadata's address: the repository at a revision, with every file's size and LFS pointer. */
export function metadataUrl(repo: string, revision: string, hub = publicHub): string {
    return new URL(`api/models/${repo}/revision/${escapeDataString(revision)}?blobs=true`, hub).toString();
}

/** Where to download a file of the repository at its commit: the URL a model version keeps, which never moves. */
export function fileUrl(model: Pick<HubModel, "repo" | "commit">, path: string, hub = publicHub): string {
    return new URL(`${model.repo}/resolve/${model.commit}/${path.split("/").map(escapeDataString).join("/")}`, hub).toString();
}

/** Where a version from the hub came from, as `taiverns model add-hf` records it. */
export function hubSource(model: Pick<HubModel, "repo" | "commit">): string {
    return `huggingface:${model.repo}@${model.commit}`;
}

/** What a source from the hub names: a repository at a commit. */
const hubSourcePattern = /^huggingface:([A-Za-z0-9][\w.-]*\/[A-Za-z0-9][\w.-]*)@([0-9a-f]{7,64})$/;

/** The hub's page of the repository a version came from, at its commit; null for a source that isn't the hub's. */
export function sourcePage(source: string, hub = publicHub): string | null {
    const match = hubSourcePattern.exec(source);
    return match === null ? null : new URL(`${match[1]}/tree/${match[2]}`, hub).toString();
}

/** The repository a version came from; null for a source that isn't the hub's, or none. */
export function sourceRepo(source: string | null): string | null {
    return hubSourcePattern.exec(source ?? "")?.[1] ?? null;
}

/** The hub's metadata for a repository at a revision, as its API answers it. */
export function parseMetadata(repo: string, revision: string, body: unknown): HubModel {
    const root = body as { sha?: unknown; cardData?: { license?: unknown; license_name?: unknown; pipeline_tag?: unknown } | null; siblings?: unknown; lastModified?: unknown; gated?: unknown; pipeline_tag?: unknown; tags?: unknown };
    if (typeof root.sha !== "string" || !Array.isArray(root.siblings)) throw new Error(`The hub's answer for ${repo} isn't a model's metadata.`);
    const text = (value: unknown) => (typeof value === "string" && value.trim() !== "" ? value.trim() : null);
    // The model card's licence, or else the hub's tag for it; a licence the hub has no id for is "other", with its name beside it in the card.
    const tagged = (Array.isArray(root.tags) ? root.tags : []).flatMap((tag) => (typeof tag === "string" && tag.startsWith("license:") ? [text(tag.slice("license:".length))] : []))[0] ?? null;
    const card = text(root.cardData?.license) ?? tagged;
    const licence = card === "other" ? (text(root.cardData?.license_name) ?? card) : card;
    const files = (root.siblings as { rfilename?: unknown; size?: unknown; lfs?: { sha256?: unknown; size?: unknown } | null }[]).flatMap((sibling): HubFile[] => {
        if (typeof sibling.rfilename !== "string") return [];
        const lfs = sibling.lfs;
        if (lfs !== null && lfs !== undefined && typeof lfs.sha256 === "string" && typeof lfs.size === "number") return [{ path: sibling.rfilename, size: lfs.size, sha256: lfs.sha256 }];
        return [{ path: sibling.rfilename, size: typeof sibling.size === "number" ? sibling.size : 0, sha256: null }];
    });
    return { repo, revision, commit: root.sha, updatedAt: text(root.lastModified), licence, files, gated: root.gated !== false && root.gated !== undefined && root.gated !== null, task: text(root.pipeline_tag) ?? text(root.cardData?.pipeline_tag) };
}

/**
 * The kinds of quest a model card's task suggests: a hint for which of the tAIvern's plugins runs a model, and for which
 * of its kinds, never more. Kinds are contracts that any plugin may run (DESIGN.md, "The clients"), so their hints live
 * here, with the hub's words, rather than with a plugin.
 */
export const taskKinds: Readonly<Record<string, readonly string[]>> = {
    "text-to-image": ["image.generate"],
    "image-to-image": ["image.edit"],
    "image-feature-extraction": ["image.embed"],
    "object-detection": ["image.detect"],
    "text-generation": ["llm.chat"],
    "image-text-to-text": ["llm.chat"],
    "image-to-3d": ["mesh.generate"],
    "text-to-3d": ["mesh.generate"],
    "text-to-audio": ["music.generate", "music.cover", "sound.generate"],
    "text-to-speech": ["speech.generate"],
};

/** The kinds a model card's task suggests; none for a task with no kind of its own. */
export function kindsOfTask(task: string | null): readonly string[] {
    return task === null ? [] : (taskKinds[task] ?? []);
}

/** Calls the hub: `fetch`, or the tests' own. */
export type Fetcher = (url: string, init: RequestInit) => Promise<Response>;

function authorization(token: string | null): Record<string, string> {
    return token === null || token.trim() === "" ? {} : { Authorization: `Bearer ${token.trim()}` };
}

/** The repository at a revision, pinned to its commit, with every file it holds. A token reaches gated and private repositories. */
export async function readModel(fetcher: Fetcher, repo: string, revision: string, token: string | null, hub = publicHub): Promise<HubModel> {
    let response: Response;
    try {
        response = await fetcher(metadataUrl(repo, revision, hub), { headers: authorization(token) });
    } catch {
        throw new Error("The hub can't be reached from this page.");
    }
    if (!response.ok) {
        const reason = response.headers.get("X-Error-Message");
        const hint = response.status === 401 || response.status === 403 || response.status === 404 ? (token === null || token.trim() === "" ? " If it is gated or private, give a token that can read it." : " Check that the token can read it, and that its terms are accepted on the hub.") : "";
        throw new Error(`The hub has no model ${repo} at ${revision} that ${token === null || token.trim() === "" ? "anyone" : "this token"} can read (${response.status}${reason === null ? "" : `: ${reason}`}).${hint}`);
    }
    return parseMetadata(repo, revision, await response.json());
}

/** A file's sha256: the hub's, from its LFS pointer; or, for a small file kept in Git, by downloading and hashing it. */
export async function fileSha256(fetcher: Fetcher, model: HubModel, file: HubFile, token: string | null, hub = publicHub): Promise<Sha256> {
    if (file.sha256 !== null) return file.sha256;
    if (file.size > maxHashedBytes) throw new Error(`${file.path} is kept in Git, not LFS, so the hub has no sha256 of it, and it is too big to download just to hash it.`);
    const response = await fetcher(fileUrl(model, file.path, hub), { headers: authorization(token) });
    if (!response.ok) throw new Error(`${file.path} couldn't be downloaded to hash it (${response.status}).`);
    return hashBlob(await response.blob());
}
