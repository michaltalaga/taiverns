// A pool's files in its owner's OneDrive (CONTEXT.md, decision 62), through Microsoft Graph: in a folder of the pool's
// own, in the app's folder, which is all the app may reach (Files.ReadWrite.AppFolder). OneDrive hands out links that
// take no key: an upload session's URL, which takes the bytes a part at a time, in order, each under 60 MiB and a
// multiple of 320 KiB but the last; and a download URL, good for a short while, which takes a Range. OneDrive checks no
// sha256: the complete checks the size, and every worker checks the sha256 of every file it downloads.

import type { Sha256 } from "@taiverns/shared";
import { AccountApi, contentRange, rangeHeader } from "./account-api";
import type { Env } from "./env";
import { BoardError } from "./errors";
import { bytesOf, type FileLinks, type FileStore, sha256OfBytes, type StoredObject, type UploadOverrides, type UploadSizes } from "./file-store";
import { type OAuthClient, registered } from "./oauth";
import type { AccountService } from "./store-providers";

const defaultLogin = "https://login.microsoftonline.com/common/oauth2/v2.0";
const defaultGraph = "https://graph.microsoft.com/v1.0";

const mib = 1024 * 1024;
/** Each part but the last is a multiple of this. */
const partUnit = 320 * 1024;
/** No request to an upload session may carry 60 MiB or more. */
const largestRequest = 60 * mib - 1;
const defaultPartBytes = 50 * mib;

/** The server's app registered with Microsoft, if it has one (ONEDRIVE_CLIENT_ID and ONEDRIVE_CLIENT_SECRET): for OneDrive, and for signing users in (sign-in-providers.ts). */
export function microsoftClient(env: Env): OAuthClient | null {
    const login = env.ONEDRIVE_LOGIN_URL ?? defaultLogin;
    const app = registered(env.ONEDRIVE_CLIENT_ID, env.ONEDRIVE_CLIENT_SECRET);
    return app === null ? null : { ...app, authorizeUrl: `${login}/authorize`, tokenUrl: `${login}/token` };
}

/** OneDrive, with the server's app registered with Microsoft, if it has one. */
export function oneDrive(env: Env): AccountService {
    const graph = env.ONEDRIVE_GRAPH_URL ?? defaultGraph;
    const client = microsoftClient(env);
    return {
        kind: "onedrive",
        name: "OneDrive",
        app: client === null ? null : { ...client, provider: "OneDrive", scopes: ["openid", "email", "offline_access", "Files.ReadWrite.AppFolder"], authorizeParameters: { response_mode: "query", prompt: "select_account" } },
        async folder(accessToken, poolId, fetch) {
            const api = new AccountApi("OneDrive", fetch, accessToken);
            // The app's own folder, Apps/{the app's name}, made on its first use.
            const root = await api.json<{ id: string; name: string }>(`${graph}/me/drive/special/approot`, {}, "open the app's folder");
            // The pool's own, named by its id: connected again, the pool finds the files it left there.
            const found = await api.send(`${graph}/me/drive/items/${root.id}:/${encodeURIComponent(poolId)}`, {}, "look for the tAIvern's folder");
            if (!found.ok && found.status !== 404) throw await api.refusal("look for the tAIvern's folder", found);
            const made = (body: string) => api.json<{ id: string }>(`${graph}/me/drive/items/${root.id}/children`, { method: "POST", headers: { "Content-Type": "application/json" }, body }, "make the tAIvern's folder");
            const folder = found.ok ? ((await found.json()) as { id: string }) : await made(JSON.stringify({ name: poolId, folder: {}, "@microsoft.graph.conflictBehavior": "fail" }));
            return { folderId: folder.id, folder: `Apps/${root.name}/${poolId}` };
        },
        open: (config, fetch) => new OneDriveStore(new AccountApi("OneDrive", fetch, config.accessToken), `${graph}/me/drive/items/${config.folderId}`),
    };
}

export class OneDriveStore implements FileStore {
    readonly links: FileLinks;
    readonly partETags = false;
    readonly requestsPerDelete = 1;

    /** `folder`: the pool's folder, as Graph names it by its id, under which keys are paths. */
    constructor(private readonly api: AccountApi, private readonly folder: string) {
        this.links = {
            singlePut: async (key, sha256, size) => {
                // A session takes no empty file: the server stores it itself.
                if (size === 0) return this.put(key, null, sha256, 0).then(() => null);
                return { url: await this.createUpload(key), headers: { "Content-Range": contentRange(0, size, size) } };
            },
            partPut: async (_key, uploadId, part, size) => ({ url: uploadId, headers: { "Content-Range": contentRange(part.offset, part.length, size) } }),
            get: async (key) => {
                const url = await this.downloadUrl(key);
                if (url === null) throw new BoardError("storeUnreachable", `OneDrive has no file ${key} in the tAIvern's folder.`);
                return url;
            },
        };
    }

    /** One request takes a file under 60 MiB; a bigger one goes in parts of 50 MiB, a multiple of 320 KiB, or of the server's override made one. */
    uploadSizes(_size: number, overrides: UploadOverrides): UploadSizes {
        const partBytes = Math.max(partUnit, Math.floor(Math.min(overrides.partBytes ?? defaultPartBytes, largestRequest) / partUnit) * partUnit);
        return { singleMaxBytes: Math.min(overrides.singleMaxBytes ?? partBytes, largestRequest), partBytes };
    }

    async head(key: string): Promise<StoredObject | null> {
        const response = await this.api.send(this.item(key), {}, `look ${key} up`);
        if (response.status === 404) return null;
        if (!response.ok) throw await this.api.refusal(`look ${key} up`, response);
        return { size: ((await response.json()) as { size: number }).size, sha256: null };
    }

    async put(key: string, body: ReadableStream | null, sha256: Sha256, _size: number): Promise<void> {
        const bytes = await bytesOf(body);
        if ((await sha256OfBytes(bytes)) !== sha256) throw new BoardError("hashMismatch", `The bytes sent don't have the sha256 ${sha256}.`);
        const response = await this.api.send(`${this.item(key)}:/content`, { method: "PUT", headers: { "Content-Type": "application/octet-stream" }, body: bytes }, `store ${key}`);
        if (!response.ok) throw await this.api.refusal(`store ${key}`, response);
        await response.body?.cancel();
    }

    async get(key: string, range: { offset: number; length: number } | null): Promise<{ body: ReadableStream } | null> {
        const url = await this.downloadUrl(key);
        if (url === null) return null;
        const response = await this.api.send(url, { headers: rangeHeader(range) }, `send ${key}`, { anonymous: true });
        if (response.status === 404) return null;
        if (!response.ok || response.body === null) throw await this.api.refusal(`send ${key}`, response);
        return { body: response.body };
    }

    async delete(key: string): Promise<void> {
        const response = await this.api.send(this.item(key), { method: "DELETE" }, `delete ${key}`);
        if (!response.ok && response.status !== 404) throw await this.api.refusal(`delete ${key}`, response);
        await response.body?.cancel();
    }

    /** An upload session, which replaces a file there already: its URL is the upload's id, and takes the parts with no key. */
    async createUpload(key: string): Promise<string> {
        const session = await this.api.json<{ uploadUrl: string }>(`${this.item(key)}:/createUploadSession`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ item: { "@microsoft.graph.conflictBehavior": "replace" } }) }, `start an upload of ${key}`);
        return session.uploadUrl;
    }

    /** OneDrive made the file once the last part came: the parts need no naming. */
    async completeUpload(key: string): Promise<number> {
        const object = await this.head(key);
        if (object === null) throw new BoardError("invalid", `OneDrive has no file for the upload of ${key}: send every part first, in order.`);
        return object.size;
    }

    async abortUpload(_key: string, uploadId: string): Promise<void> {
        const response = await this.api.send(uploadId, { method: "DELETE" }, "abandon an upload", { anonymous: true });
        if (!response.ok && response.status !== 404) throw await this.api.refusal("abandon an upload", response);
        await response.body?.cancel();
    }

    async list(prefix: string): Promise<string[]> {
        const response = await this.api.send(`${this.item(prefix.replace(/\/$/, ""))}:/children?$select=name&$top=1000`, {}, `list ${prefix}`);
        if (response.status === 404) return [];
        if (!response.ok) throw await this.api.refusal(`list ${prefix}`, response);
        return ((await response.json()) as { value: { name: string }[] }).value.map((child) => `${prefix}${child.name}`);
    }

    /** The file's download URL, which takes no key for a short while; null when there is no file. */
    private async downloadUrl(key: string): Promise<string | null> {
        const response = await this.api.send(this.item(key), {}, `find ${key}`);
        if (response.status === 404) return null;
        if (!response.ok) throw await this.api.refusal(`find ${key}`, response);
        const url = ((await response.json()) as { "@microsoft.graph.downloadUrl"?: string })["@microsoft.graph.downloadUrl"];
        if (url === undefined) throw new BoardError("storeUnreachable", `OneDrive gave no download URL for ${key}.`);
        return url;
    }

    /** The item at the key's path under the pool's folder. */
    private item(key: string): string {
        return `${this.folder}:/${key.split("/").map(encodeURIComponent).join("/")}`;
    }
}
