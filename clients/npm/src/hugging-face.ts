// Reading a model on the Hugging Face hub: its files' sha256 and sizes from the hub's metadata, without downloading the
// weights (DESIGN.md, "Adding a model"). The hub stores big files with Git LFS, whose pointer is the file's sha256; a
// small file kept in Git has only a Git hash, so it is downloaded and hashed, which costs little.

import type { ModelFile, Sha256 } from "@taiverns/shared";
import { type CallOptions, TaivernsError } from "./api";
import { fetchSha256 } from "./files";

/** A model repository on the hub, at one commit. */
export interface HubModel {
    repo: string;
    commit: string;
    /** The model card's licence, if it names one. */
    licence: string | null;
    files: HubFile[];
}

/** A file of a hub repository: its path, size, and its sha256 if the hub knows it (a file in Git LFS). */
export interface HubFile {
    path: string;
    size: number;
    sha256: Sha256 | null;
}

export interface HuggingFaceOptions {
    /** Another hub than the public one, such as a mirror. */
    hub?: string | URL;
    /** A token for gated or private models, such as `process.env.HF_TOKEN`. It goes only to the hub. */
    token?: string;
    fetch?: typeof globalThis.fetch;
}

/** The hub's answer to `GET /api/models/{repo}/revision/{revision}?blobs=true`, as far as it is read. */
interface HubMetadata {
    sha: string;
    cardData?: { license?: unknown } | null;
    siblings: { rfilename: string; size?: number; lfs?: { sha256: string; size: number } | null }[];
}

/** The repository at its commit, from the hub's metadata. */
export function parseHubModel(repo: string, metadata: unknown): HubModel {
    const { sha, cardData, siblings } = metadata as HubMetadata;
    if (typeof sha !== "string" || !Array.isArray(siblings)) throw new Error(`The hub's answer for ${repo} has no commit or no files.`);
    const licence = typeof cardData?.license === "string" ? cardData.license : null;
    const files = siblings.map(({ rfilename, size, lfs }) => (lfs ? { path: rfilename, size: lfs.size, sha256: lfs.sha256 } : { path: rfilename, size: size ?? 0, sha256: null }));
    return { repo, commit: sha, licence, files };
}

export class HuggingFace {
    /** The public hub. */
    static readonly publicHub = "https://huggingface.co/";

    /** A file kept in Git rather than LFS is downloaded to hash it, up to this size. */
    static readonly maxHashedBytes = 50 * 1024 * 1024;

    readonly hub: URL;
    private readonly token: string | null;
    private readonly fetch: typeof globalThis.fetch;

    constructor(options: HuggingFaceOptions = {}) {
        this.hub = new URL(options.hub ?? HuggingFace.publicHub);
        this.token = options.token ?? null;
        this.fetch = options.fetch ?? globalThis.fetch;
    }

    /** The repository at a revision (a branch, a tag or a commit), pinned to its commit, with every file it holds. */
    async read(repo: string, revision = "main", options: CallOptions = {}): Promise<HubModel> {
        const response = await this.get(new URL(`api/models/${repo}/revision/${encodeURIComponent(revision)}?blobs=true`, this.hub), options.signal);
        if (!response.ok) {
            await response.body?.cancel();
            throw new Error(`The hub has no model ${repo} at ${revision} that this token can read: ${response.status}.`);
        }
        return parseHubModel(repo, await response.json());
    }

    /** Where to download a file of the repository at its commit. */
    fileUrl(model: HubModel, path: string): URL {
        return new URL(`${model.repo}/resolve/${model.commit}/${path.split("/").map(encodeURIComponent).join("/")}`, this.hub);
    }

    /** The model files for a version, one per role, with their hashes: from the hub's metadata, or by hashing a small file kept in Git. Each keeps its path in the repository as its path in the version's folder. */
    async files(model: HubModel, pathsByRole: Record<string, string>, options: CallOptions = {}): Promise<ModelFile[]> {
        const files: ModelFile[] = [];
        for (const [role, path] of Object.entries(pathsByRole)) {
            const file = model.files.find((candidate) => candidate.path === path);
            if (file === undefined) throw new Error(`${model.repo} has no file ${path} at ${model.commit}.`);
            const url = this.fileUrl(model, path);
            files.push({ role, sha256: file.sha256 ?? (await this.hash(url, file, options.signal)), size: file.size, url: url.toString(), path });
        }
        return files;
    }

    private async hash(url: URL, file: HubFile, signal: AbortSignal | undefined): Promise<Sha256> {
        if (file.size > HuggingFace.maxHashedBytes) throw new Error(`${file.path} is kept in Git, not LFS, so the hub has no sha256 of it, and it is too big to download just to hash it.`);
        try {
            return await fetchSha256(this.fetch, (headers) => [url, { headers: { ...this.authorization(), ...headers } }], { signal });
        } catch (error) {
            if (error instanceof TaivernsError) throw new Error(`The hub refused ${file.path}: ${error.status}.`);
            throw error;
        }
    }

    private get(url: URL, signal: AbortSignal | undefined): Promise<Response> {
        return this.fetch(url, { headers: this.authorization(), signal });
    }

    private authorization(): Record<string, string> {
        return this.token === null ? {} : { Authorization: `Bearer ${this.token}` };
    }
}
