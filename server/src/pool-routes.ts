// A pool's HTTP routes: its jobs, and its workers' connections and reports. The Cloudflare Worker authorized the key
// for the pool with the directory, and passes the request on with the principal in a header.
//
//   GET  /pools/{pool}/board                account (of a member), admin: the board at a glance, for the dashboard
//   POST /pools/{pool}/jobs                 client
//   GET  /pools/{pool}/jobs                 account (of a member), admin: a page of the pool's jobs, newest first
//   GET  /pools/{pool}/jobs/{id}            client (its own account's jobs), account (any of the pool's), admin
//   POST /pools/{pool}/jobs/{id}/cancel     client and account (their own account's jobs), admin
//   GET  /pools/{pool}/jobs/{id}/events     client (its own account's jobs), admin: a WebSocket
//   POST /pools/{pool}/jobs/{id}/done       worker
//   POST /pools/{pool}/jobs/{id}/failed     worker
//   GET  /pools/{pool}/workers/connect      worker: a WebSocket

import { allow, type Principal, principalHeader } from "./auth";
import type { Board } from "./board";
import { BoardError, errorResponse, json, refusal } from "./errors";
import { parseDone, parseFailed, parseJobListQuery, parsePostJob, readJson } from "./validate";

/** Accepts the WebSockets: a worker's connection, and a quest giver's following a job. */
export interface WebSocketAcceptor {
    acceptWorker(workerId: string, accountId: string): Promise<Response>;
    acceptWatcher(principal: Principal, jobId: string): Promise<Response>;
}

export async function handlePoolRequest(request: Request, board: Board, sockets: WebSocketAcceptor): Promise<Response> {
    try {
        return await route(request, board, sockets);
    } catch (error) {
        return refusal(error);
    }
}

async function route(request: Request, board: Board, sockets: WebSocketAcceptor): Promise<Response> {
    const header = request.headers.get(principalHeader);
    if (header === null) return errorResponse("unauthorized", "The request didn't come through the Cloudflare Worker.");
    const principal = JSON.parse(header) as Principal;
    const method = request.method;
    const [pools, poolId, collection, id, action, ...rest] = new URL(request.url).pathname.split("/").filter((segment) => segment !== "").map(decodeURIComponent);
    if (pools !== "pools" || poolId === undefined || rest.length > 0) return notFound(request);

    if (collection === "board" && id === undefined && method === "GET") {
        allow(principal, "account", "admin");
        return json(await board.boardView());
    }

    if (collection === "jobs") {
        if (id === undefined && method === "POST") {
            const posted = await board.postJob(allow(principal, "client"), poolId, parsePostJob(await readJson(request)));
            return json(posted.job, posted.created ? 201 : 200);
        }
        if (id === undefined && method === "GET") {
            allow(principal, "account", "admin");
            const query = parseJobListQuery(new URL(request.url).searchParams);
            return json(await board.listJobs(query.states, query.before, query.limit));
        }
        if (id !== undefined) {
            if (action === undefined && method === "GET") return json(await board.getJob(allow(principal, "client", "account", "admin"), id));
            if (action === "cancel" && method === "POST") return json(await board.cancelJob(allow(principal, "client", "account", "admin"), id));
            if (action === "events" && method === "GET") return sockets.acceptWatcher(webSocket(request, allow(principal, "client", "admin")), id);
            if (action === "done" && method === "POST") {
                const report = parseDone(await readJson(request));
                return json(await board.done(workerId(allow(principal, "worker")), id, report.attempt, report.result, report.record));
            }
            if (action === "failed" && method === "POST") return json(await board.failed(workerId(allow(principal, "worker")), id, parseFailed(await readJson(request))));
        }
    }

    if (collection === "workers" && id === "connect" && action === undefined && method === "GET") {
        const worker = webSocket(request, allow(principal, "worker"));
        return sockets.acceptWorker(workerId(worker), worker.accountId!);
    }

    return notFound(request);
}

function notFound(request: Request): Response {
    return errorResponse("notFound", `There is no ${request.method} ${new URL(request.url).pathname}.`);
}

function workerId(principal: Principal): string {
    if (principal.keyId === null || principal.accountId === null) throw new BoardError("forbidden", "Only a worker key that belongs to an account may run jobs.");
    return principal.keyId;
}

function webSocket(request: Request, principal: Principal): Principal {
    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") throw new BoardError("invalid", "This call is a WebSocket: send Upgrade: websocket.");
    return principal;
}
