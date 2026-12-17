// OneDrive and Google Drive in memory, answering the calls the server's stores make (onedrive-store.ts,
// google-drive-store.ts) and the links clients follow, the way the providers' docs say they answer: sign-in with a code,
// tokens that expire and renew, an app's folder, upload sessions that take no key, and download links. A test signs the
// owner in by following the server's authorize URL with `signIn`. Tests hand `fetch` to a pool's Durable Object in place
// of the network; the contract tests reach both over HTTP (fake-accounts-server.mjs), so it is TypeScript that Node runs
// as it is: no syntax Node can't strip.

type FetchLike = (request: Request) => Promise<Response>;

const mib = 1024 * 1024;

/** The account each fake signs in, as its identity token names it. */
export const fakeAccount = "owner@example.test";

/** A provider's app and tokens: the part OAuth 2.0 shares between the two. */
class FakeTokens {
    readonly clientId: string;
    readonly clientSecret: string;
    readonly codes = new Map<string, { redirectUri: string; scope: string; offline: boolean }>();
    readonly accessTokens = new Map<string, number>();
    readonly refreshTokens = new Set<string>();
    /** How long an access token lasts. */
    lifetimeSeconds = 3600;
    /** Set, a renewal is refused, as once the owner took the app's access away. */
    refuseRenewal = false;
    /** Whether a renewal gives a new refresh token too, as Microsoft's does. */
    readonly rotates: boolean;
    /** What the provider was asked for, by the last sign-in. */
    lastAuthorize: URL | null = null;
    /** The claims of the account the fake signs in to, as its identity token gives them, for the app's id. */
    identity: Record<string, unknown> = { email: fakeAccount, email_verified: true };
    private count = 0;

    constructor(clientId: string, clientSecret: string, rotates: boolean) {
        this.clientId = clientId;
        this.clientSecret = clientSecret;
        this.rotates = rotates;
    }

    /** The owner signs in and agrees: the provider sends the browser back to the redirect URI, with a code and the state. */
    signIn(authorizeUrl: string, offlineNeeds: (url: URL) => boolean): string {
        const url = new URL(authorizeUrl);
        this.lastAuthorize = url;
        const back = new URL(url.searchParams.get("redirect_uri")!);
        if (url.searchParams.get("client_id") !== this.clientId) back.searchParams.set("error", "unauthorized_client");
        else {
            const code = `code-${++this.count}`;
            this.codes.set(code, { redirectUri: back.toString(), scope: url.searchParams.get("scope") ?? "", offline: offlineNeeds(url) });
            back.searchParams.set("code", code);
        }
        back.searchParams.set("state", url.searchParams.get("state") ?? "");
        return back.toString();
    }

    async token(request: Request, now: number): Promise<Response> {
        const form = new URLSearchParams(await request.text());
        if (form.get("client_id") !== this.clientId || form.get("client_secret") !== this.clientSecret) return oauthError(401, "invalid_client", "The app's id or secret is wrong.");
        if (form.get("grant_type") === "authorization_code") {
            const code = this.codes.get(form.get("code") ?? "");
            this.codes.delete(form.get("code") ?? "");
            if (code === undefined || code.redirectUri !== form.get("redirect_uri")) return oauthError(400, "invalid_grant", "The code is unknown, used, or for another redirect URI.");
            return this.issue(now, code.offline, code.scope.split(" ").includes("openid"));
        }
        if (form.get("grant_type") === "refresh_token") {
            if (this.refuseRenewal || !this.refreshTokens.has(form.get("refresh_token") ?? "")) return oauthError(400, "invalid_grant", "The refresh token was revoked.");
            return this.issue(now, this.rotates, false);
        }
        return oauthError(400, "unsupported_grant_type", "The grant isn't one this provider gives.");
    }

    /** Whether the request carries a live access token, in its Authorization header or, if `inQuery`, its access_token parameter. */
    authorized(request: Request, now: number, inQuery: boolean): boolean {
        const token = request.headers.get("Authorization")?.replace(/^Bearer /, "") ?? (inQuery ? new URL(request.url).searchParams.get("access_token") : null);
        const expiresAt = token === null || token === undefined ? undefined : this.accessTokens.get(token);
        return expiresAt !== undefined && expiresAt > now;
    }

    private issue(now: number, refresh: boolean, identity: boolean): Response {
        const accessToken = `access-${++this.count}`;
        this.accessTokens.set(accessToken, now + this.lifetimeSeconds * 1000);
        const answer: Record<string, unknown> = { access_token: accessToken, token_type: "Bearer", expires_in: this.lifetimeSeconds };
        if (refresh) {
            answer.refresh_token = `refresh-${++this.count}`;
            this.refreshTokens.add(answer.refresh_token as string);
        }
        if (identity) answer.id_token = `${base64url({ alg: "none" })}.${base64url({ aud: this.clientId, ...this.identity })}.`;
        return Response.json(answer);
    }
}

/** OneDrive through Microsoft Graph: the app's folder, items by path, upload sessions and download URLs. */
export class FakeOneDrive {
    readonly origin: string;
    readonly tokens = new FakeTokens("my-onedrive-app", "my-onedrive-secret", true);
    /** The app's folder's name, as Graph names it: Apps/{this}. */
    readonly appName = "tAIverns";
    /** Files by their path under the app's folder. */
    readonly files = new Map<string, Uint8Array>();
    /** Folders by their path under the app's folder; "" is the app's folder. */
    readonly folders = new Set<string>([""]);
    /** Every request, in order, with whether it carried an Authorization header. */
    readonly requests: { method: string; url: URL; authorization: boolean; headers: Headers }[] = [];
    /** The time, which tests move with the server's clock. */
    now: () => number = () => Date.now();
    /** This many of the next calls with the key are answered 504, as by a gateway that timed out for a moment. */
    gatewayTimeouts = 0;
    private readonly sessions = new Map<string, { path: string; size: number; chunks: Uint8Array[]; next: number }>();
    private readonly downloads = new Map<string, string>();
    private count = 0;

    constructor(origin = "https://onedrive.test") {
        this.origin = origin;
    }

    /** The server's variables that point it at this fake. */
    env(): Record<string, string> {
        return { ONEDRIVE_CLIENT_ID: this.tokens.clientId, ONEDRIVE_CLIENT_SECRET: this.tokens.clientSecret, ONEDRIVE_LOGIN_URL: `${this.origin}/common/oauth2/v2.0`, ONEDRIVE_GRAPH_URL: `${this.origin}/v1.0` };
    }

    signIn(authorizeUrl: string): string {
        return this.tokens.signIn(authorizeUrl, (url) => (url.searchParams.get("scope") ?? "").split(" ").includes("offline_access"));
    }

    readonly fetch: FetchLike = async (request) => {
        const url = new URL(request.url);
        this.requests.push({ method: request.method, url, authorization: request.headers.has("Authorization"), headers: request.headers });
        if (url.origin !== this.origin) throw new TypeError(`No OneDrive at ${url.origin}.`);
        const path = url.pathname;
        if (path === "/common/oauth2/v2.0/authorize") return Response.redirect(this.signIn(url.toString()), 302);
        if (path === "/common/oauth2/v2.0/token" && request.method === "POST") return this.tokens.token(request, this.now());
        if (path.startsWith("/upload/")) return this.session(request, path.slice("/upload/".length));
        if (path.startsWith("/download/")) return this.download(request, path.slice("/download/".length));
        if (!path.startsWith("/v1.0/")) return graphError(404, "itemNotFound", "No such call.");
        if (!this.tokens.authorized(request, this.now(), false)) return graphError(401, "InvalidAuthenticationToken", "Access token is empty or expired.");
        if (this.gatewayTimeouts > 0) {
            this.gatewayTimeouts--;
            return graphError(504, "UnknownError", "The gateway timed out.");
        }
        if (path === "/v1.0/me/drive/special/approot" && request.method === "GET") return Response.json({ id: "approot", name: this.appName, folder: {} });

        const match = /^\/v1\.0\/me\/drive\/items\/([^/:]+)(?::\/([^:]*))?(?::\/(content|createUploadSession|children))?$|^\/v1\.0\/me\/drive\/items\/([^/:]+)\/children$/.exec(path);
        if (match === null) return graphError(404, "itemNotFound", "No such call.");
        if (match[4] !== undefined) return this.makeFolder(request, this.pathOf(match[4]));
        const base = this.pathOf(match[1]!);
        if (base === null) return graphError(404, "itemNotFound", "The item doesn't exist.");
        const item = join(base, (match[2] ?? "").split("/").map(decodeURIComponent).join("/"));
        const action = match[3];
        if (action === "content" && request.method === "PUT") {
            this.store(item, new Uint8Array(await request.arrayBuffer()));
            return Response.json({ id: this.idOf(item), size: this.files.get(item)!.length }, { status: 201 });
        }
        if (action === "createUploadSession" && request.method === "POST") {
            const id = `session-${++this.count}`;
            this.sessions.set(id, { path: item, size: -1, chunks: [], next: 0 });
            return Response.json({ uploadUrl: `${this.origin}/upload/${id}`, expirationDateTime: new Date(this.now() + 7 * 86_400_000).toISOString() });
        }
        if (action === "children" && request.method === "GET") {
            if (!this.folders.has(item)) return graphError(404, "itemNotFound", "The folder doesn't exist.");
            const names = [...this.files.keys(), ...this.folders].filter((other) => other !== item && parentOf(other) === item).map((other) => other.slice(item === "" ? 0 : item.length + 1));
            return Response.json({ value: names.map((name) => ({ name })) });
        }
        if (action !== undefined) return graphError(405, "invalidRequest", "No such call.");
        if (request.method === "DELETE") {
            const existed = this.files.delete(item) || this.folders.delete(item);
            return existed ? new Response(null, { status: 204 }) : graphError(404, "itemNotFound", "The item doesn't exist.");
        }
        if (request.method === "GET") {
            if (this.folders.has(item)) return Response.json({ id: this.idOf(item), name: item.split("/").at(-1), folder: {} });
            const bytes = this.files.get(item);
            if (bytes === undefined) return graphError(404, "itemNotFound", "The item doesn't exist.");
            const token = `download-${++this.count}`;
            this.downloads.set(token, item);
            return Response.json({ id: this.idOf(item), name: item.split("/").at(-1), size: bytes.length, file: {}, "@microsoft.graph.downloadUrl": `${this.origin}/download/${token}` });
        }
        return graphError(405, "invalidRequest", "No such call.");
    };

    /** The file, as the tests see it: under the pool's folder, by its key. */
    file(poolId: string, key: string): Uint8Array | undefined {
        return this.files.get(`${poolId}/${key}`);
    }

    private store(path: string, bytes: Uint8Array): void {
        for (let folder = parentOf(path); folder !== ""; folder = parentOf(folder)) this.folders.add(folder);
        this.files.set(path, bytes);
    }

    private async makeFolder(request: Request, parent: string | null): Promise<Response> {
        if (parent === null || request.method !== "POST") return graphError(404, "itemNotFound", "The item doesn't exist.");
        const { name } = (await request.json()) as { name: string };
        const path = join(parent, name);
        if (this.folders.has(path) || this.files.has(path)) return graphError(409, "nameAlreadyExists", "An item of that name is there already.");
        this.folders.add(path);
        return Response.json({ id: this.idOf(path), name, folder: {} }, { status: 201 });
    }

    /** An upload session: parts in order, each with its Content-Range, under 60 MiB and a multiple of 320 KiB but the last, and no key. */
    private async session(request: Request, id: string): Promise<Response> {
        const session = this.sessions.get(id);
        if (session === undefined) return graphError(404, "itemNotFound", "The upload session doesn't exist.");
        if (request.method === "DELETE") {
            this.sessions.delete(id);
            return new Response(null, { status: 204 });
        }
        if (request.headers.has("Authorization")) return graphError(401, "unauthenticated", "An upload URL takes no Authorization header.");
        const range = /^bytes (\d+)-(\d+)\/(\d+)$/.exec(request.headers.get("Content-Range") ?? "");
        const bytes = new Uint8Array(await request.arrayBuffer());
        if (range === null) return graphError(400, "invalidRange", "A part needs a Content-Range.");
        const [start, end, size] = [Number(range[1]), Number(range[2]), Number(range[3])];
        if (start !== session.next || end - start + 1 !== bytes.length || (session.size !== -1 && size !== session.size)) return graphError(416, "invalidRange", "The parts must come in order, each its own range.");
        if (bytes.length >= 60 * mib || (end + 1 < size && bytes.length % (320 * 1024) !== 0)) return graphError(400, "invalidRange", "Each part is under 60 MiB, and a multiple of 320 KiB but the last.");
        session.size = size;
        session.chunks.push(bytes);
        session.next = end + 1;
        if (session.next < size) return Response.json({ nextExpectedRanges: [`${session.next}-`] }, { status: 202 });
        this.sessions.delete(id);
        this.store(session.path, concat(session.chunks));
        return Response.json({ id: this.idOf(session.path), size }, { status: 201 });
    }

    /** A download URL: no key, and a Range. */
    private download(request: Request, token: string): Response {
        const path = this.downloads.get(token);
        const bytes = path === undefined ? undefined : this.files.get(path);
        if (bytes === undefined) return new Response(null, { status: 404 });
        return ranged(request, bytes);
    }

    /** The path an item's id names: "approot", or a folder's. */
    private pathOf(id: string): string | null {
        if (id === "approot") return "";
        const path = decodeURIComponent(id.replace(/^item-/, ""));
        return this.folders.has(path) ? path : null;
    }

    private idOf(path: string): string {
        return `item-${encodeURIComponent(path)}`;
    }
}

interface DriveFile {
    id: string;
    name: string;
    parent: string;
    folder: boolean;
    bytes: Uint8Array;
    sha256: string;
    createdTime: number;
}

/** Google Drive through its API: files by id in folders, queries, uploads in one request or a resumable session, and downloads. */
export class FakeGoogleDrive {
    readonly origin: string;
    readonly tokens = new FakeTokens("my-google-app", "my-google-secret", false);
    readonly files = new Map<string, DriveFile>();
    readonly requests: { method: string; url: URL; authorization: boolean; headers: Headers }[] = [];
    now: () => number = () => Date.now();
    /** This many of the next calls with the key are answered 504, as by a gateway that timed out for a moment. */
    gatewayTimeouts = 0;
    private readonly sessions = new Map<string, { name: string; parent: string; replaces: string | null; size: number }>();
    private count = 0;

    constructor(origin = "https://google.test") {
        this.origin = origin;
    }

    env(): Record<string, string> {
        return { GOOGLE_CLIENT_ID: this.tokens.clientId, GOOGLE_CLIENT_SECRET: this.tokens.clientSecret, GOOGLE_AUTH_URL: `${this.origin}/o/oauth2/v2/auth`, GOOGLE_TOKEN_URL: `${this.origin}/token`, GOOGLE_API_URL: this.origin };
    }

    /** A refresh token comes only with offline access, and only when the owner is asked to consent. */
    signIn(authorizeUrl: string): string {
        return this.tokens.signIn(authorizeUrl, (url) => url.searchParams.get("access_type") === "offline" && url.searchParams.get("prompt") === "consent");
    }

    readonly fetch: FetchLike = async (request) => {
        const url = new URL(request.url);
        this.requests.push({ method: request.method, url, authorization: request.headers.has("Authorization"), headers: request.headers });
        if (url.origin !== this.origin) throw new TypeError(`No Google at ${url.origin}.`);
        const path = url.pathname;
        if (path === "/o/oauth2/v2/auth") return Response.redirect(this.signIn(url.toString()), 302);
        if (path === "/token" && request.method === "POST") return this.tokens.token(request, this.now());
        // A resumable session's URL takes the bytes with no key.
        if (url.searchParams.has("upload_id")) return this.session(request, url.searchParams.get("upload_id")!);
        if (!this.tokens.authorized(request, this.now(), true)) return driveError(401, "Request had invalid authentication credentials.");
        if (this.gatewayTimeouts > 0) {
            this.gatewayTimeouts--;
            return driveError(504, "The gateway timed out.");
        }

        if (path === "/drive/v3/files" && request.method === "GET") return Response.json({ files: this.query(url) });
        if (path === "/drive/v3/files" && request.method === "POST") {
            const metadata = (await request.json()) as { name: string; mimeType?: string; parents: string[] };
            const file = await this.add(metadata.name, metadata.parents[0]!, metadata.mimeType === folderType, new Uint8Array(0));
            return Response.json({ id: file.id });
        }
        const one = /^\/drive\/v3\/files\/([^/]+)$/.exec(path);
        if (one !== null) {
            const file = this.files.get(one[1]!);
            if (file === undefined) return driveError(404, "File not found.");
            if (request.method === "DELETE") {
                this.files.delete(file.id);
                return new Response(null, { status: 204 });
            }
            if (request.method === "GET" && url.searchParams.get("alt") === "media") return ranged(request, file.bytes);
        }
        if (path === "/upload/drive/v3/files" && request.method === "POST" && url.searchParams.get("uploadType") === "multipart") {
            const { metadata, media } = parseMultipart(new Uint8Array(await request.arrayBuffer()), request.headers.get("Content-Type") ?? "");
            const file = await this.add(metadata.name, metadata.parents[0]!, false, media);
            return Response.json({ id: file.id });
        }
        const update = /^\/upload\/drive\/v3\/files(?:\/([^/]+))?$/.exec(path);
        if (update !== null && url.searchParams.get("uploadType") === "resumable") {
            const replaces = update[1] ?? null;
            const metadata = replaces === null ? ((await request.json()) as { name: string; parents: string[] }) : { name: this.files.get(replaces)?.name ?? "", parents: [this.files.get(replaces)?.parent ?? ""] };
            const id = `session-${++this.count}`;
            this.sessions.set(id, { name: metadata.name, parent: metadata.parents[0]!, replaces, size: Number(request.headers.get("X-Upload-Content-Length")) });
            return new Response(null, { headers: { Location: `${this.origin}/upload/drive/v3/files?uploadType=resumable&upload_id=${id}` } });
        }
        if (update?.[1] !== undefined && url.searchParams.get("uploadType") === "media" && request.method === "PATCH") {
            const file = this.files.get(update[1]);
            if (file === undefined) return driveError(404, "File not found.");
            await this.replace(file, new Uint8Array(await request.arrayBuffer()));
            return Response.json({ id: file.id });
        }
        return driveError(404, "No such call.");
    };

    /** The files of a key under the pool's folder, tAIverns/{pool id}, newest first. */
    find(poolId: string, key: string): DriveFile[] {
        let parent = this.folder("root", "tAIverns");
        parent = parent === null ? null : this.folder(parent, poolId);
        const segments = key.split("/");
        for (const segment of segments.slice(0, -1)) parent = parent === null ? null : this.folder(parent, segment);
        return [...this.files.values()].filter((file) => file.parent === parent && file.name === segments.at(-1) && !file.folder).sort((a, b) => b.createdTime - a.createdTime);
    }

    private folder(parent: string, name: string): string | null {
        return [...this.files.values()].find((file) => file.folder && file.parent === parent && file.name === name)?.id ?? null;
    }

    private async add(name: string, parent: string, folder: boolean, bytes: Uint8Array): Promise<DriveFile> {
        const file: DriveFile = { id: `file-${++this.count}`, name, parent, folder, bytes, sha256: "", createdTime: this.count };
        await this.replace(file, bytes);
        this.files.set(file.id, file);
        return file;
    }

    private async replace(file: DriveFile, bytes: Uint8Array): Promise<void> {
        file.bytes = bytes;
        file.sha256 = [...new Uint8Array(await crypto.subtle.digest("SHA-256", bytes))].map((byte) => byte.toString(16).padStart(2, "0")).join("");
    }

    /** The files a query names: `name = '…'`, `'…' in parents`, `mimeType = '…'` and `trashed = false`, with `and`. */
    private query(url: URL): Record<string, unknown>[] {
        const clauses = (url.searchParams.get("q") ?? "").split(/ and (?=(?:[^']*'[^']*')*[^']*$)/);
        const unquote = (value: string) => value.replace(/\\(.)/g, "$1");
        let found = [...this.files.values()];
        for (const clause of clauses) {
            const name = /^name = '((?:[^'\\]|\\.)*)'$/.exec(clause);
            const parent = /^'((?:[^'\\]|\\.)*)' in parents$/.exec(clause);
            const mime = /^mimeType = '([^']*)'$/.exec(clause);
            if (name !== null) found = found.filter((file) => file.name === unquote(name[1]!));
            else if (parent !== null) found = found.filter((file) => file.parent === unquote(parent[1]!));
            else if (mime !== null) found = found.filter((file) => file.folder === (mime[1] === folderType));
            else if (clause !== "trashed = false") throw new Error(`The fake can't read the query ${clause}.`);
        }
        const order = url.searchParams.get("orderBy") ?? "";
        found.sort((a, b) => (order === "createdTime desc" ? b.createdTime - a.createdTime : a.createdTime - b.createdTime));
        return found.map((file) => ({ id: file.id, name: file.name, size: file.folder ? undefined : String(file.bytes.length), sha256Checksum: file.folder ? undefined : file.sha256 }));
    }

    /** A resumable session: the bytes in one request; a part of them answers 308, as Drive does. Cancelled, 499. */
    private async session(request: Request, id: string): Promise<Response> {
        const session = this.sessions.get(id);
        if (session === undefined) return driveError(404, "The upload session doesn't exist.");
        if (request.method === "DELETE") {
            this.sessions.delete(id);
            return new Response(null, { status: 499 });
        }
        const bytes = new Uint8Array(await request.arrayBuffer());
        const range = /^bytes (\d+)-(\d+)\/(\d+)$/.exec(request.headers.get("Content-Range") ?? "");
        if (range !== null && Number(range[2]) + 1 < Number(range[3])) return new Response(null, { status: 308, headers: { Range: `bytes=0-${range[2]}` } });
        if (bytes.length !== session.size) return driveError(400, "The bytes aren't the size the session was started with.");
        this.sessions.delete(id);
        const replaced = session.replaces === null ? undefined : this.files.get(session.replaces);
        if (replaced !== undefined) await this.replace(replaced, bytes);
        const file = replaced ?? (await this.add(session.name, session.parent, false, bytes));
        return Response.json({ id: file.id, name: file.name, size: String(bytes.length) });
    }
}

const folderType = "application/vnd.google-apps.folder";

function join(folder: string, name: string): string {
    return folder === "" ? name : name === "" ? folder : `${folder}/${name}`;
}

function parentOf(path: string): string {
    return path.includes("/") ? path.slice(0, path.lastIndexOf("/")) : "";
}

/** The bytes, or the Range of them the request asks for. */
function ranged(request: Request, bytes: Uint8Array): Response {
    const range = /^bytes=(\d+)-(\d*)$/.exec(request.headers.get("Range") ?? "");
    if (range === null) return new Response(bytes);
    const end = range[2] === "" ? bytes.length - 1 : Math.min(Number(range[2]), bytes.length - 1);
    return new Response(bytes.slice(Number(range[1]), end + 1), { status: 206, headers: { "Content-Range": `bytes ${range[1]}-${end}/${bytes.length}` } });
}

/** Drive's multipart upload: the file's metadata as JSON, then its bytes. */
function parseMultipart(body: Uint8Array, contentType: string): { metadata: { name: string; parents: string[] }; media: Uint8Array } {
    const boundary = new TextEncoder().encode(`--${/boundary=([^;]+)/.exec(contentType)![1]}`);
    const starts: number[] = [];
    for (let at = indexOf(body, boundary, 0); at !== -1; at = indexOf(body, boundary, at + boundary.length)) starts.push(at);
    const part = (index: number) => {
        const from = starts[index]! + boundary.length;
        const headersEnd = indexOf(body, new TextEncoder().encode("\r\n\r\n"), from) + 4;
        return body.slice(headersEnd, starts[index + 1]! - 2);
    };
    return { metadata: JSON.parse(new TextDecoder().decode(part(0))) as { name: string; parents: string[] }, media: part(1) };
}

function indexOf(haystack: Uint8Array, needle: Uint8Array, from: number): number {
    outer: for (let at = from; at <= haystack.length - needle.length; at++) {
        for (let index = 0; index < needle.length; index++) if (haystack[at + index] !== needle[index]) continue outer;
        return at;
    }
    return -1;
}

function concat(chunks: Uint8Array[]): Uint8Array {
    const all = new Uint8Array(chunks.reduce((total, chunk) => total + chunk.length, 0));
    let offset = 0;
    for (const chunk of chunks) {
        all.set(chunk, offset);
        offset += chunk.length;
    }
    return all;
}

/** GitHub, for signing users in: an OAuth app, which isn't OpenID Connect, and the account's emails through GitHub's API, each with whether GitHub verified it. */
export class FakeGitHub {
    readonly origin: string;
    readonly tokens = new FakeTokens("my-github-app", "my-github-secret", false);
    /** The account's emails, as GitHub lists them. */
    emails: { email: string; primary: boolean; verified: boolean }[] = [{ email: fakeAccount, primary: true, verified: true }];
    now: () => number = () => Date.now();

    constructor(origin = "https://github.test") {
        this.origin = origin;
    }

    env(): Record<string, string> {
        return { GITHUB_CLIENT_ID: this.tokens.clientId, GITHUB_CLIENT_SECRET: this.tokens.clientSecret, GITHUB_LOGIN_URL: `${this.origin}/login/oauth`, GITHUB_API_URL: `${this.origin}/api` };
    }

    signIn(authorizeUrl: string): string {
        return this.tokens.signIn(authorizeUrl, () => false);
    }

    readonly fetch: FetchLike = async (request) => {
        const url = new URL(request.url);
        if (url.origin !== this.origin) throw new TypeError(`No GitHub at ${url.origin}.`);
        const path = url.pathname;
        if (path === "/login/oauth/authorize") return Response.redirect(this.signIn(url.toString()), 302);
        if (path === "/login/oauth/access_token" && request.method === "POST") return this.tokens.token(request, this.now());
        if (path === "/api/user/emails" && request.method === "GET") {
            // GitHub refuses a call with no User-Agent.
            if (!request.headers.has("User-Agent")) return Response.json({ message: "Request forbidden by administrative rules. Please make sure your request has a User-Agent header." }, { status: 403 });
            if (!this.tokens.authorized(request, this.now(), false)) return Response.json({ message: "Bad credentials" }, { status: 401 });
            return Response.json(this.emails);
        }
        return Response.json({ message: "Not Found" }, { status: 404 });
    };
}

function base64url(value: unknown): string {
    return btoa(JSON.stringify(value)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function oauthError(status: number, error: string, description: string): Response {
    return Response.json({ error, error_description: description }, { status });
}

function graphError(status: number, code: string, message: string): Response {
    return Response.json({ error: { code, message } }, { status });
}

function driveError(status: number, message: string): Response {
    return Response.json({ error: { code: status, message } }, { status });
}
