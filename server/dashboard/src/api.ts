// The server's API, as the dashboard calls it: the same calls any user's key can make (DESIGN.md, "The server").
// The dashboard is served by the same Cloudflare Worker, so the calls go to its own origin.

import type { Account, AccountRole, AccountStoreKind, AddModelVersionRequest, AuthorizeStoreRequest, AuthorizeStoreResponse, BeginSignInResponse, BoardView, CompleteUploadRequest, ConnectStoreRequest, CreatedJoinLink, CreatedKey, CreateKeyRequest, CreatePoolRequest, ErrorCode, ErrorResponse, Job, JobFilters, JobPage, JobState, JoinLink, Key, Me, Member, Model, ModelVersion, PageAnswer, PageRequest, Pairing, Pool, PoolSettings, PoolStats, PoolStorage, PoolStore, SetupResponse, SetupStatus, Sha256, SignedIn, SignInOptions, SignInProvider, UpdateAccountRequest, UpdatePoolSettingsRequest, UploadPlan, UploadRequest, UploadResponse } from "@taiverns/shared";
import { session } from "./session";

/** A refusal from the server, with its code and message; status 0 when the server couldn't be reached. */
export class ApiError extends Error {
    constructor(readonly status: number, readonly code: ErrorCode | null, message: string) {
        super(message);
        this.name = "ApiError";
    }
}

async function request(method: string, path: string, body?: unknown): Promise<Response> {
    const headers: Record<string, string> = {};
    const authorization = session.authorization();
    if (authorization !== null) headers.Authorization = authorization;
    if (body !== undefined) headers["Content-Type"] = "application/json";
    let response: Response;
    try {
        response = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
    } catch {
        throw new ApiError(0, null, "The server can't be reached.");
    }
    if (response.ok) return response;
    const text = await response.text();
    let refusal: ErrorResponse["error"] | null = null;
    try {
        refusal = (JSON.parse(text) as ErrorResponse).error ?? null;
    } catch {
        // Not one of the server's refusals: a proxy's page, say.
    }
    throw new ApiError(response.status, refusal?.code ?? null, refusal?.message ?? `${method} ${path}: ${response.status}`);
}

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
    return (await (await request(method, path, body)).json()) as T;
}

const pool = (id: string) => `/pools/${encodeURIComponent(id)}`;

/**
 * Which of a tAIvern's quests a page of its history holds: in any of `states` (all for none), of `kind` and with `model`,
 * with every one of `tags`, and run by the peon `worker`; any kind, model or peon for null.
 */
export interface JobFilter {
    states: readonly JobState[];
    kind: string | null;
    model: string | null;
    tags: readonly string[];
    worker: string | null;
}

export const api = {
    setupStatus: () => call<SetupStatus>("GET", "/setup"),
    setup: (name: string, email: string) => call<SetupResponse>("POST", "/setup", { name, email }),
    /** Checks an email and password, before the dashboard keeps the password; the server answers 401 for a wrong one. */
    signIn: (email: string, password: string) => call<Me>("POST", "/sign-in", { email, password }),
    /** The providers the server also signs users in with (CONTEXT.md, decision 67). */
    signInOptions: () => call<SignInOptions>("GET", "/sign-in"),
    /** Where to send the browser to sign in with the provider; `verifier` is this tab's own secret, which ends the sign-in. */
    beginSignIn: (provider: SignInProvider, verifier: string) => call<BeginSignInResponse>("POST", `/sign-in/${provider}`, { verifier }),
    /** Ends a sign-in with a provider, with the verifier this tab began it with: a new account key, which the dashboard keeps and revokes as it signs out. */
    signInKey: (provider: SignInProvider, verifier: string) => call<SignedIn>("POST", `/sign-in/${provider}/key`, { verifier }),
    me: () => call<Me>("GET", "/me"),

    pools: () => call<Pool[]>("GET", "/pools"),
    pool: (id: string) => call<Pool>("GET", pool(id)),
    openPool: (request: CreatePoolRequest) => call<Pool>("POST", "/pools", request),
    join: (id: string) => call<Member[]>("POST", `${pool(id)}/join`),
    members: (id: string) => call<Member[]>("GET", `${pool(id)}/members`),
    addMember: (id: string, accountId: string) => call<Member[]>("POST", `${pool(id)}/members`, { accountId }),
    removeMember: (id: string, accountId: string) => call<Member[]>("DELETE", `${pool(id)}/members/${encodeURIComponent(accountId)}`),
    poolKeys: (id: string) => call<Key[]>("GET", `${pool(id)}/keys`),
    /** A peon of the user's joins the tAIvern, and its peon starts serving it: by its own user. */
    addPeon: (id: string, keyId: string) => call<Key>("PUT", `${pool(id)}/keys/${encodeURIComponent(keyId)}`),
    /** A peon leaves the tAIvern, and its peon stops serving it: by its own user, or the tAIvern's owner. */
    removePeon: (id: string, keyId: string) => call<Key>("DELETE", `${pool(id)}/keys/${encodeURIComponent(keyId)}`),

    joinLinks: (id: string) => call<JoinLink[]>("GET", `${pool(id)}/join-links`),
    createJoinLink: (id: string) => call<CreatedJoinLink>("POST", `${pool(id)}/join-links`),
    revokeJoinLink: (id: string, linkId: string) => call<JoinLink>("DELETE", `${pool(id)}/join-links/${encodeURIComponent(linkId)}`),
    /** The code goes in the body, never in an address, which a server or proxy might log. */
    findPairing: (code: string) => call<Pairing>("POST", "/pairings/find", { code }),
    /** A new peon, for the pools picked; or the machine takes the place of one of the user's peons, keeping its pools. */
    approvePairing: (code: string, approval: { pools: string[] } | { replaces: string }) => call<Pairing>("POST", "/pairings/approve", { code, ...approval }),

    /** What a peon's own page asks of its peon, by the peon's own user (CONTEXT.md, decision 84): the peon's answer, whatever its status. */
    peonPage: (id: string, peonId: string, request: PageRequest) => call<PageAnswer>("POST", `${pool(id)}/workers/${encodeURIComponent(peonId)}/page`, request),
    board: (id: string) => call<BoardView>("GET", `${pool(id)}/board`),
    jobFilters: (id: string) => call<JobFilters>("GET", `${pool(id)}/job-filters`),
    /** The tallies of the tAIvern's ended attempts, from the day `since` (`YYYY-MM-DD`, in UTC) on, or of every day for null. */
    stats: (id: string, since: string | null) => call<PoolStats>("GET", `${pool(id)}/stats${since === null ? "" : `?${new URLSearchParams({ since })}`}`),
    jobs: (id: string, { states, kind, model, tags, worker }: JobFilter, before: string | null, limit = 30) => {
        const search = new URLSearchParams([...states.map((state) => ["state", state]), ...tags.map((tag) => ["tag", tag])]);
        for (const [name, value] of [["kind", kind], ["model", model], ["worker", worker]] as const) if (value !== null) search.set(name, value);
        if (before !== null) search.set("before", before);
        search.set("limit", String(limit));
        return call<JobPage>("GET", `${pool(id)}/jobs?${search}`);
    },
    job: (poolId: string, id: string) => call<Job>("GET", `${pool(poolId)}/jobs/${encodeURIComponent(id)}`),
    cancel: (poolId: string, id: string) => call<Job>("POST", `${pool(poolId)}/jobs/${encodeURIComponent(id)}/cancel`),
    /** Deletes an ended quest, with its input and loot: by its own account, the tAIvern's owner or an admin. */
    deleteJob: (poolId: string, id: string) => call<Job>("DELETE", `${pool(poolId)}/jobs/${encodeURIComponent(id)}`),

    models: (poolId: string) => call<Model[]>("GET", `${pool(poolId)}/models`),
    modelVersions: (poolId: string, name: string) => call<ModelVersion[]>("GET", `${pool(poolId)}/models/${encodeURIComponent(name)}/versions`),
    setCurrentVersion: (poolId: string, name: string, version: number) => call<Model>("PUT", `${pool(poolId)}/models/${encodeURIComponent(name)}/current`, { version }),
    /** Removes a version that isn't the current one; its record stays, and its files go once nothing else names them. */
    removeModelVersion: (poolId: string, name: string, version: number) => call<ModelVersion>("DELETE", `${pool(poolId)}/models/${encodeURIComponent(name)}/versions/${version}`),
    /** Removes a model with all its versions, refused while an open quest runs one. */
    removeModel: (poolId: string, name: string) => call<Model>("DELETE", `${pool(poolId)}/models/${encodeURIComponent(name)}`),
    /** Adds a version and points the name at it; `created` is false when it was the current version already, which then stays. */
    addModelVersion: async (poolId: string, name: string, version: AddModelVersionRequest) => {
        const response = await request("POST", `${pool(poolId)}/models/${encodeURIComponent(name)}/versions`, version);
        return { version: (await response.json()) as ModelVersion, created: response.status === 201 };
    },

    /** Whether the tAIvern holds a file, by its sha256. */
    holdsFile: async (poolId: string, sha256: Sha256) => {
        try {
            await request("HEAD", `${pool(poolId)}/files/${sha256}`);
            return true;
        } catch (error) {
            // A HEAD answer has no body to give its code: 404 is a file it never held, 410 one its store deleted.
            if (error instanceof ApiError && (error.status === 404 || error.status === 410)) return false;
            throw error;
        }
    },
    /** Asks to upload a file: the tAIvern holds it already, or the plan to send it by. */
    askUpload: (poolId: string, sha256: Sha256, size: number) => call<UploadResponse>("POST", `${pool(poolId)}/files`, { sha256, size } satisfies UploadRequest),
    /** Ends an upload plan; its link carries what it needs, and no key. */
    completeUpload: async (complete: NonNullable<UploadPlan["complete"]>, body: CompleteUploadRequest) => {
        let response: Response;
        try {
            response = await fetch(complete.url, { method: complete.method, headers: { "Content-Type": "application/json", ...complete.headers }, body: JSON.stringify(body) });
        } catch {
            throw new ApiError(0, null, "The server can't be reached.");
        }
        if (!response.ok) {
            const refusal = ((await response.json().catch(() => null)) as ErrorResponse | null)?.error ?? null;
            throw new ApiError(response.status, refusal?.code ?? null, refusal?.message ?? `The upload couldn't be completed: ${response.status}`);
        }
    },

    /** The store connected, a bucket or a folder in an account; null while it has none. */
    store: async (id: string) => {
        try {
            return await call<PoolStore>("GET", `${pool(id)}/store`);
        } catch (error) {
            if (error instanceof ApiError && error.code === "notFound") return null;
            throw error;
        }
    },
    connectStore: (id: string, store: ConnectStoreRequest) => call<PoolStore>("PUT", `${pool(id)}/store`, store),
    /** Where to send the browser to sign in to OneDrive or Google Drive, which sends it back to the server, and on to the Storage tab. */
    authorizeStore: (id: string, kind: AccountStoreKind) => call<AuthorizeStoreResponse>("POST", `${pool(id)}/store/authorize`, { kind } satisfies AuthorizeStoreRequest),
    disconnectStore: (id: string) => call<PoolStore>("DELETE", `${pool(id)}/store`),

    /** The tAIvern's settings, which its owner changes. */
    settings: (id: string) => call<PoolSettings>("GET", `${pool(id)}/settings`),
    updateSettings: (id: string, change: UpdatePoolSettingsRequest) => call<PoolSettings>("PATCH", `${pool(id)}/settings`, change),
    /** What the tAIvern deletes from its bucket, for its owner. */
    storage: (id: string) => call<PoolStorage>("GET", `${pool(id)}/storage`),

    /** A file's bytes; the call carries the key, so the dashboard can't simply link to it. */
    file: async (poolId: string, sha256: string) => (await request("GET", `${pool(poolId)}/files/${sha256}`)).blob(),

    keys: (accountId: string) => call<Key[]>("GET", `/accounts/${encodeURIComponent(accountId)}/keys`),
    createKey: (accountId: string, key: CreateKeyRequest) => call<CreatedKey>("POST", `/accounts/${encodeURIComponent(accountId)}/keys`, key),
    revokeKey: (accountId: string, keyId: string) => call<Key>("DELETE", `/accounts/${encodeURIComponent(accountId)}/keys/${encodeURIComponent(keyId)}`),
    /** Revokes a peon's key; what the peon ran goes to another of the account's peons, `runsTo`, or stays under its name for null. */
    deletePeon: (accountId: string, keyId: string, runsTo: string | null) => call<Key>("DELETE", `/accounts/${encodeURIComponent(accountId)}/keys/${encodeURIComponent(keyId)}${runsTo === null ? "" : `?${new URLSearchParams({ runsTo })}`}`),

    accounts: () => call<Account[]>("GET", "/accounts"),
    createAccount: (name: string, email: string, role: AccountRole) => call<Account>("POST", "/accounts", { name, email, role }),
    updateAccount: (accountId: string, changes: UpdateAccountRequest) => call<Account>("PATCH", `/accounts/${encodeURIComponent(accountId)}`, changes),
    setAccountRole: (accountId: string, role: AccountRole) => call<Account>("PUT", `/accounts/${encodeURIComponent(accountId)}/role`, { role }),
    deleteAccount: (accountId: string) => call<Account>("DELETE", `/accounts/${encodeURIComponent(accountId)}`),
    restoreAccount: (accountId: string) => call<Account>("POST", `/accounts/${encodeURIComponent(accountId)}/restore`),
};
