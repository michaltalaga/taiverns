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
    licence: string | null;
    files: HubFile[];
    /** Whether the hub asks people to accept terms before they download, so that peons need a token for it too. */
    gated: boolean;
}

/** A file of a repository: its path and size, and its sha256 when the hub knows it (a file in LFS). */
export interface HubFile {
    path: string;
    size: number;
    sha256: Sha256 | null;
}

/** What someone typed to name a repository: "my-org/my-model", or its page's address, maybe at a revision ("…/tree/v1"). */
export function parseRepo(typed: string): { repo: string; revision: string | null } | null {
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
    if (parts.length >= 4 && (parts[2] === "tree" || parts[2] === "blob" || parts[2] === "resolve")) return { repo, revision: decodeURIComponent(parts[3]!) };
    return parts.length === 2 ? { repo, revision: null } : null;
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

/** The hub's page of the repository a version came from, at its commit; null for a source that isn't the hub's. */
export function sourcePage(source: string, hub = publicHub): string | null {
    const match = /^huggingface:([A-Za-z0-9][\w.-]*\/[A-Za-z0-9][\w.-]*)@([0-9a-f]{7,64})$/.exec(source);
    return match === null ? null : new URL(`${match[1]}/tree/${match[2]}`, hub).toString();
}

/** The hub's metadata for a repository at a revision, as its API answers it. */
export function parseMetadata(repo: string, revision: string, body: unknown): HubModel {
    const root = body as { sha?: unknown; cardData?: { license?: unknown } | null; siblings?: unknown; gated?: unknown };
    if (typeof root.sha !== "string" || !Array.isArray(root.siblings)) throw new Error(`The hub's answer for ${repo} isn't a model's metadata.`);
    const licence = typeof root.cardData?.license === "string" ? root.cardData.license : null;
    const files = (root.siblings as { rfilename?: unknown; size?: unknown; lfs?: { sha256?: unknown; size?: unknown } | null }[]).flatMap((sibling): HubFile[] => {
        if (typeof sibling.rfilename !== "string") return [];
        const lfs = sibling.lfs;
        if (lfs !== null && lfs !== undefined && typeof lfs.sha256 === "string" && typeof lfs.size === "number") return [{ path: sibling.rfilename, size: lfs.size, sha256: lfs.sha256 }];
        return [{ path: sibling.rfilename, size: typeof sibling.size === "number" ? sibling.size : 0, sha256: null }];
    });
    return { repo, revision, commit: root.sha, licence, files, gated: root.gated !== false && root.gated !== undefined && root.gated !== null };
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
