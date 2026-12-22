// A pool's HTTP routes: its jobs, and its workers' connections and reports. The Cloudflare Worker authorized the key
// for the pool with the directory, and passes the request on with the principal in a header.
//
//   GET  /pools/{pool}/board                account (of a member), admin: the board at a glance, for the dashboard
//   GET  /pools/{pool}/stats                account (of a member), admin: its ended attempts, tallied by day, kind, model version, quest giver, worker and outcome
//   GET  /pools/{pool}/queue                worker, account (of a member), admin: what the queued jobs need and why they wait, for a peon's setup
//   POST /pools/{pool}/jobs                 client
//   GET  /pools/{pool}/jobs                 client (its own account's jobs), account (of a member: any of the pool's), admin: a page of them, newest first, by state, kind, model, tag and worker
//   GET  /pools/{pool}/job-filters          account (of a member), admin: the kinds, models and tags of its jobs, to list them by
//   GET  /pools/{pool}/jobs/{id}            client (its own account's jobs), account (any of the pool's), admin
//   POST /pools/{pool}/jobs/{id}/cancel     client and account (their own account's jobs), admin
//   DELETE /pools/{pool}/jobs/{id}          account (its own account's ended jobs, or any of the pool's for its owner), admin: the job goes, with its input and loot
//   POST /pools/{pool}/jobs/{id}/done       worker
//   POST /pools/{pool}/jobs/{id}/failed     worker
//   GET  /pools/{pool}/events               client: a WebSocket, one for each quest giver, over which it follows its own account's jobs, serving the files of some
//   GET  /pools/{pool}/workers/connect      worker: a WebSocket
//   POST /pools/{pool}/workers/{id}/page    account (the worker's own user's alone): what its page asks, open on the dashboard, answered by the worker
//   POST /pools/{pool}/workers/{id}/page/{request}           worker (itself): its answer
//   GET  /pools/{pool}/models                                any key of the pool: its models, each with its current version
//   GET  /pools/{pool}/models/{name}                         any key of the pool
//   GET  /pools/{pool}/models/{name}/versions                any key of the pool: newest first
//   GET  /pools/{pool}/models/{name}/versions/{n}            any key of the pool
//   POST /pools/{pool}/models/{name}/versions                the owner's own account and client keys, admin: adds a version, and points the name at it
//   PUT  /pools/{pool}/models/{name}/current                 the owner's own account and client keys, admin: points the name at another version
//   DELETE /pools/{pool}/models/{name}/versions/{n}          the owner's account key, admin: removes a version, but for the one the name points at
//   DELETE /pools/{pool}/models/{name}                       the owner's account key, admin: removes the model with all its versions
//   GET    /pools/{pool}/store                               the owner's account key, admin: the store connected, without its secret or tokens
//   PUT    /pools/{pool}/store                               the owner's account key, admin: connects a bucket, once it took and gave back an object
//   POST   /pools/{pool}/store/authorize                     the owner's account key, admin: where to sign in to OneDrive or Google Drive, to connect a folder there
//   DELETE /pools/{pool}/store                               the owner's account key, admin: disconnects it
//   GET    /pools/{pool}/settings                            account (of a member), admin: the pool's settings
//   PATCH  /pools/{pool}/settings                            the owner's account key, admin: changes them
//   GET    /pools/{pool}/storage                             the owner's account key, admin: what the store holds, and what the pool deletes from it
//
// "admin" is an admin's own account key.

import type { AccountStoreKind, AuthorizeStoreResponse, PoolSettings } from "@taiverns/shared";
import { allow, type Principal, principalHeader } from "./auth";
import type { Board } from "./board";
import type { SettingsRow } from "./board-store";
import { BoardError, errorResponse, json, refusal } from "./errors";
import type { S3Credentials } from "./presign";
import { storeView } from "./store-providers";
import { maxPageAnswerLength, maxPageRequestLength, parseAddModelVersion, parseAuthorizeStore, parseConnectStore, parseDone, parseFailed, parseJobListQuery, parsePageAnswer, parsePageRequest, parsePostJob, parseSetCurrentVersion, parseStatsQuery, parseUpdateSettings, readJson } from "./validate";
import type { WorkerPages } from "./worker-pages";

/** Accepts the WebSockets: a worker's connection, and a quest giver's, over which it follows jobs, serving the files of some. */
export interface WebSocketAcceptor {
    acceptWorker(workerId: string, accountId: string): Promise<Response>;
    acceptClient(principal: Principal): Promise<Response>;
}

/** How a store is connected (store-providers.ts): a bucket checked before, an account signed in to; a BoardError says why not. */
export interface StoreConnector {
    probeBucket(credentials: S3Credentials): Promise<void>;
    authorizeUrl(kind: AccountStoreKind, redirectUri: string, state: string): string;
}

/** Where a provider sends the owner's browser back once they signed in, on the server the request came to. */
export function storeRedirectUri(request: Request, kind: AccountStoreKind): string {
    return `${new URL(request.url).origin}/oauth/${kind}`;
}

export async function handlePoolRequest(request: Request, board: Board, sockets: WebSocketAcceptor, stores: StoreConnector, pages: WorkerPages): Promise<Response> {
    try {
        return await route(request, board, sockets, stores, pages);
    } catch (error) {
        return refusal(error);
    }
}

async function route(request: Request, board: Board, sockets: WebSocketAcceptor, stores: StoreConnector, pages: WorkerPages): Promise<Response> {
    const header = request.headers.get(principalHeader);
    if (header === null) return errorResponse("unauthorized", "The request didn't come through the Cloudflare Worker.");
    const principal = JSON.parse(header) as Principal;
    const method = request.method;
    const [pools, poolId, collection, id, action, number, ...rest] = new URL(request.url).pathname.split("/").filter((segment) => segment !== "").map(decodeURIComponent);
    if (pools !== "pools" || poolId === undefined || rest.length > 0) return notFound(request);

    if (collection === "models") return models(request, board, principal, id, action, number);
    if (collection === "workers" && id !== undefined && action === "page" && method === "POST") return workerPage(request, pages, principal, id, number);
    if (number !== undefined) return notFound(request);
    if (collection === "store" && (id === undefined || (id === "authorize" && action === undefined))) return store(request, board, principal, stores, poolId, id);
    if (collection === "settings" && id === undefined) return settings(request, board, principal);
    if (collection === "storage" && id === undefined && method === "GET") {
        ownerOnly(principal, "A pool's storage is seen by its owner's own account key, or an admin.");
        return json(await board.storageView());
    }

    if (collection === "board" && id === undefined && method === "GET") {
        allow(principal, "account");
        return json(await board.boardView());
    }

    if (collection === "job-filters" && id === undefined && method === "GET") {
        allow(principal, "account");
        return json(await board.jobFilters());
    }

    if (collection === "stats" && id === undefined && method === "GET") {
        allow(principal, "account");
        return json(await board.statsView(parseStatsQuery(new URL(request.url).searchParams).sinceDay));
    }

    if (collection === "queue" && id === undefined && method === "GET") {
        allow(principal, "worker", "account");
        return json(await board.queueView());
    }

    if (collection === "jobs") {
        if (id === undefined && method === "POST") {
            const posted = await board.postJob(allow(principal, "client"), poolId, parsePostJob(await readJson(request)));
            return json(posted.job, posted.created ? 201 : 200);
        }
        if (id === undefined && method === "GET") {
            return json(await board.listJobs(allow(principal, "client", "account"), parseJobListQuery(new URL(request.url).searchParams)));
        }
        if (id !== undefined) {
            if (action === undefined && method === "GET") return json(await board.getJob(allow(principal, "client", "account"), id));
            if (action === "cancel" && method === "POST") return json(await board.cancelJob(allow(principal, "client", "account"), id));
            if (action === undefined && method === "DELETE") return json(await board.deleteJob(allow(principal, "account"), id));
            if (action === "done" && method === "POST") {
                const report = parseDone(await readJson(request));
                return json(await board.done(allow(principal, "worker").keyId, id, report.attempt, report.result, report.record));
            }
            if (action === "failed" && method === "POST") return json(await board.failed(allow(principal, "worker").keyId, id, parseFailed(await readJson(request))));
        }
    }

    if (collection === "events" && id === undefined && method === "GET") return sockets.acceptClient(webSocket(request, allow(principal, "client")));

    if (collection === "workers" && id === "connect" && action === undefined && method === "GET") {
        const worker = webSocket(request, allow(principal, "worker"));
        return sockets.acceptWorker(worker.keyId, worker.accountId);
    }

    return notFound(request);
}

/** A worker's page, open on the dashboard: its own user's request, answered by the worker; or, with the request's id, that answer. */
async function workerPage(request: Request, pages: WorkerPages, principal: Principal, workerId: string, requestId: string | undefined): Promise<Response> {
    if (requestId === undefined) return json(await pages.ask(allow(principal, "account"), workerId, parsePageRequest(await readJson(request, maxPageRequestLength))));
    if (allow(principal, "worker").keyId !== workerId) throw new BoardError("forbidden", "A worker answers for its own page alone.");
    pages.answer(workerId, requestId, parsePageAnswer(await readJson(request, maxPageAnswerLength)));
    return json({});
}

/**
 * Any key of the pool reads its models. Its owner's own account key and client keys (agents on the owner's projects) and
 * admins add them; a client key of another account doesn't, and a worker's key doesn't: a worker reports what it has
 * and runs what it is given (CONTEXT.md, decision 30).
 */
async function models(request: Request, board: Board, principal: Principal, name: string | undefined, part: string | undefined, number: string | undefined): Promise<Response> {
    const method = request.method;
    if (name === undefined) return method === "GET" ? json(await board.models.list()) : notFound(request);
    if (part === undefined && method === "GET") return json(await board.models.get(name));
    if (part === undefined && method === "DELETE") {
        ownerOnly(principal, "A pool's models are removed by its owner's own account key, or an admin.");
        return json(await board.removeModel(name));
    }
    if (part === "versions" && number === undefined) {
        if (method === "GET") return json(await board.models.versions(name));
        if (method === "POST") {
            mayChangeModels(principal);
            const added = await board.models.add(principal, name, parseAddModelVersion(await readJson(request)));
            return json(added.version, added.created ? 201 : 200);
        }
    }
    if (part === "versions" && number !== undefined && (method === "GET" || method === "DELETE")) {
        const version = Number(number);
        if (!Number.isInteger(version)) return notFound(request);
        if (method === "GET") return json(await board.models.version(name, version));
        ownerOnly(principal, "A pool's model versions are removed by its owner's own account key, or an admin.");
        return json(await board.removeModelVersion(name, version));
    }
    if (part === "current" && number === undefined && method === "PUT") {
        mayChangeModels(principal);
        return json(await board.models.setCurrent(name, parseSetCurrentVersion(await readJson(request))));
    }
    return notFound(request);
}

/** For the pool's owner's own account key and admins alone: not a client key, even the owner's, whose agents add models but don't take them away (CONTEXT.md, decision 61). */
function ownerOnly(principal: Principal, message: string): void {
    if (!principal.admin && !(principal.role === "account" && principal.ownsPool === true)) throw new BoardError("forbidden", message);
}

function mayChangeModels(principal: Principal): void {
    if (principal.admin || ((principal.role === "account" || principal.role === "client") && principal.ownsPool === true)) return;
    throw new BoardError("forbidden", "A pool's models are added and changed by its owner's own account key and client keys, or an admin.");
}

/**
 * The pool's store: the bucket its owner connected, or the folder in their account (CONTEXT.md, decisions 36 and 62).
 * Only the owner's own account key and admins see or change it: it holds the key that signs for the bucket, or the
 * account's tokens, which no call returns, and a project's client key has no business moving the pool's files elsewhere.
 */
async function store(request: Request, board: Board, principal: Principal, stores: StoreConnector, poolId: string, part: string | undefined): Promise<Response> {
    if (!principal.admin && !(principal.role === "account" && principal.ownsPool === true)) throw new BoardError("forbidden", "A pool's store is seen and changed by its owner's own account key, or an admin.");
    const none = () => new BoardError("notFound", "The pool has no store connected: its files go directly between clients and workers.");
    const method = request.method;
    if (part === "authorize") {
        if (method !== "POST") return notFound(request);
        const { kind } = parseAuthorizeStore(await readJson(request));
        const redirectUri = storeRedirectUri(request, kind);
        const { state, expiresAt } = await board.beginStoreAuthorization(poolId, kind, redirectUri);
        return json({ url: stores.authorizeUrl(kind, redirectUri, state), expiresAt: new Date(expiresAt).toISOString() } satisfies AuthorizeStoreResponse);
    }
    if (method === "GET") {
        const connected = await board.connectedStore();
        if (connected === null) throw none();
        return json(storeView(connected));
    }
    if (method === "PUT") {
        const credentials = parseConnectStore(await readJson(request));
        await stores.probeBucket(credentials);
        const connected = await board.connectStore({ kind: "s3", ...credentials });
        return json(storeView(connected.store), connected.created ? 201 : 200);
    }
    if (method === "DELETE") {
        const removed = await board.disconnectStore();
        if (removed === null) throw none();
        return json(storeView(removed));
    }
    return notFound(request);
}

/** The pool's settings: its members see them, and its owner changes them. */
async function settings(request: Request, board: Board, principal: Principal): Promise<Response> {
    if (request.method === "GET") {
        if (!principal.admin) allow(principal, "account");
        return json(settingsView(await board.poolSettings()));
    }
    if (request.method === "PATCH") {
        if (!principal.admin && !(principal.role === "account" && principal.ownsPool === true)) throw new BoardError("forbidden", "A pool's settings are changed by its owner's own account key, or an admin.");
        return json(settingsView(await board.updatePoolSettings(parseUpdateSettings(await readJson(request)))));
    }
    return notFound(request);
}

function settingsView(settings: SettingsRow): PoolSettings {
    return { clientAwaySeconds: settings.clientAwaySeconds, keepInputsSeconds: settings.keepInputsSeconds, keepOutputsSeconds: settings.keepOutputsSeconds, keepModelFilesSeconds: settings.keepModelFilesSeconds };
}

/** Field by field, so that the secret can't slip in. */
function notFound(request: Request): Response {
    return errorResponse("notFound", `There is no ${request.method} ${new URL(request.url).pathname}.`);
}

function webSocket(request: Request, principal: Principal): Principal {
    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") throw new BoardError("invalid", "This call is a WebSocket: send Upgrade: websocket.");
    return principal;
}
