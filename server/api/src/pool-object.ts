// A pool's Durable Object: one per pool (tAIvern), named by the pool's id, so each pool's board handles one request at
// a time and each job goes to exactly one worker without locks (DESIGN.md, "The server"). It holds the Board, gives it
// SQLite storage, the hibernating WebSockets and the alarm, and answers the Cloudflare Worker's calls for the file routes
// and the directory's to close workers' connections.

import type { JobEvent, ServerMessage, Sha256, Signal } from "@taiverns/shared";
import { DurableObject } from "cloudflare:workers";
import type { Principal } from "./auth";
import { type AlarmScheduler, Board, type Clock, type Connections, type NewUpload, systemClock } from "./board";
import type { StoreConfigRow, UploadRow } from "./board-store";
import type { Env } from "./env";
import { BoardError } from "./errors";
import { handlePoolRequest, type WebSocketAcceptor } from "./pool-routes";
import { type FetchLike, probeStore } from "./s3-store";
import { SqliteBoardStore } from "./sqlite-board-store";
import { parseServingMessage, parseWorkerMessage } from "./validate";

/** A worker's connection, or a quest giver's following a job; `serving` when it serves the job's files too (`?serve=1`). */
type Attachment = { kind: "worker"; workerId: string; connectionId: string } | { kind: "watcher"; jobId: string; serving: boolean };

const open = 1;
const workerTag = (workerId: string) => `worker:${workerId}`;
const watcherTag = (jobId: string) => `job:${jobId}`;
const servingTag = (jobId: string) => `serving:${jobId}`;

export class PoolObject extends DurableObject<Env> implements WebSocketAcceptor {
    /** The board's clock. Tests swap it for one they move by hand. */
    clock: Clock = systemClock;
    /** How the pool reaches a bucket being connected as its store. Tests swap it for a fake one. */
    fetcher: FetchLike = (request) => fetch(request);
    /** How long a quest giver has to close its connection to a job that ended, before the server closes it (`closeWhenLeft`). Tests shorten it. */
    endedGraceMs = 5000;
    private readonly board: Board;

    constructor(ctx: DurableObjectState, env: Env) {
        super(ctx, env);
        const settings = { leaseMs: seconds(env.LEASE_SECONDS, 60) * 1000 };
        this.board = new Board(new SqliteBoardStore(ctx.storage.sql), { now: () => this.clock.now() }, new SocketConnections(ctx, () => this.endedGraceMs), new StorageAlarm(ctx.storage), settings);
    }

    override async fetch(request: Request): Promise<Response> {
        return handlePoolRequest(request, this.board, this, (credentials) => probeStore(credentials, this.fetcher, () => new Date(this.clock.now())));
    }

    override async alarm(): Promise<void> {
        await this.board.expire();
    }

    async acceptWorker(workerId: string, accountId: string): Promise<Response> {
        for (const old of this.ctx.getWebSockets(workerTag(workerId))) close(old, 4000, "A newer connection of this worker replaced this one.");
        const [client, server] = Object.values(new WebSocketPair()) as [WebSocket, WebSocket];
        const connectionId = crypto.randomUUID();
        this.ctx.acceptWebSocket(server, [workerTag(workerId)]);
        server.serializeAttachment({ kind: "worker", workerId, connectionId } satisfies Attachment);
        await this.board.connectWorker(workerId, accountId, connectionId);
        return new Response(null, { status: 101, webSocket: client });
    }

    async acceptWatcher(principal: Principal, jobId: string, serving: boolean): Promise<Response> {
        const first = await this.board.firstEvent(principal, jobId);
        const [client, server] = Object.values(new WebSocketPair()) as [WebSocket, WebSocket];
        this.ctx.acceptWebSocket(server, serving ? [watcherTag(jobId), servingTag(jobId)] : [watcherTag(jobId)]);
        server.serializeAttachment({ kind: "watcher", jobId, serving } satisfies Attachment);
        server.send(JSON.stringify(first));
        if (first.type === "end") closeWhenLeft([server], this.endedGraceMs);
        else if (serving) await this.board.clientServing(jobId);
        return new Response(null, { status: 101, webSocket: client });
    }

    override async webSocketMessage(socket: WebSocket, message: string | ArrayBuffer): Promise<void> {
        const attachment = socket.deserializeAttachment() as Attachment;
        const text = typeof message === "string" ? message : new TextDecoder().decode(message);
        if (attachment.kind === "watcher") {
            // A client serving the job's files sends signals for its worker; one that doesn't parse is dropped, as is anything a mere watcher sends.
            if (!attachment.serving) return;
            try {
                await this.board.signalFromClient(attachment.jobId, parseServingMessage(text));
            } catch (error) {
                if (!(error instanceof BoardError)) throw error;
            }
            return;
        }
        try {
            await this.board.workerMessage(attachment.workerId, attachment.connectionId, parseWorkerMessage(text));
        } catch (error) {
            if (!(error instanceof BoardError)) throw error;
            socket.send(JSON.stringify({ type: "error", code: error.code, message: error.message } satisfies ServerMessage));
        }
    }

    override async webSocketClose(socket: WebSocket): Promise<void> {
        await this.closed(socket);
    }

    override async webSocketError(socket: WebSocket): Promise<void> {
        await this.closed(socket);
    }

    // The file routes run in the Cloudflare Worker, and call these.

    /** The bucket the pool's owner connected; null while it has none. */
    async storeConfig(): Promise<StoreConfigRow | null> {
        return this.board.storeConfig();
    }

    async holdsFile(sha256: Sha256): Promise<boolean> {
        return this.board.holdsFile(sha256);
    }

    async addFile(sha256: Sha256, size: number): Promise<void> {
        await this.board.addFile(sha256, size);
    }

    async createUpload(upload: NewUpload): Promise<{ token: string; expiresAt: number }> {
        return this.board.createUpload(upload);
    }

    async checkUpload(token: string, sha256: Sha256): Promise<UploadRow | null> {
        return this.board.checkUpload(token, sha256);
    }

    async finishUpload(token: string): Promise<void> {
        await this.board.finishUpload(token);
    }

    // The directory calls this when a worker key is revoked or its account leaves the pool.

    async closeWorkers(workerIds: string[], reason: string): Promise<void> {
        this.board.closeWorkers(workerIds, reason);
    }

    private async closed(socket: WebSocket): Promise<void> {
        const attachment = socket.deserializeAttachment() as Attachment;
        if (attachment.kind === "worker") await this.board.disconnectWorker(attachment.workerId, attachment.connectionId);
        close(socket, 1000, "Closed.");
        // Closed first, so that it no longer counts among the job's serving sockets.
        if (attachment.kind === "watcher" && attachment.serving) await this.board.clientGone(attachment.jobId);
    }
}

class SocketConnections implements Connections {
    constructor(private readonly ctx: DurableObjectState, private readonly endedGraceMs: () => number) {}

    isWorkerConnected(workerId: string): boolean {
        return this.open(workerTag(workerId)).length > 0;
    }

    sendToWorker(workerId: string, message: ServerMessage): boolean {
        const sockets = this.open(workerTag(workerId));
        for (const socket of sockets) send(socket, message);
        return sockets.length > 0;
    }

    closeWorker(workerId: string, reason: string): void {
        for (const socket of this.ctx.getWebSockets(workerTag(workerId))) close(socket, 4001, reason);
    }

    hasWatchers(jobId: string): boolean {
        return this.open(watcherTag(jobId)).length > 0;
    }

    sendToWatchers(jobId: string, event: JobEvent): void {
        for (const socket of this.open(watcherTag(jobId))) send(socket, event);
    }

    closeWatchers(jobId: string): void {
        closeWhenLeft(this.ctx.getWebSockets(watcherTag(jobId)), this.endedGraceMs());
    }

    isServing(jobId: string): boolean {
        return this.open(servingTag(jobId)).length > 0;
    }

    sendToServing(jobId: string, signal: Signal): boolean {
        const sockets = this.open(servingTag(jobId));
        for (const socket of sockets) send(socket, signal);
        return sockets.length > 0;
    }

    private open(tag: string): WebSocket[] {
        return this.ctx.getWebSockets(tag).filter((socket) => socket.readyState === open);
    }
}

class StorageAlarm implements AlarmScheduler {
    constructor(private readonly storage: DurableObjectStorage) {}

    async wakeAt(at: number | null, replace: boolean): Promise<void> {
        if (at === null) {
            if (replace) await this.storage.deleteAlarm();
            return;
        }
        const current = await this.storage.getAlarm();
        if (replace || current === null || at < current) await this.storage.setAlarm(at);
    }
}

function send(socket: WebSocket, message: ServerMessage | JobEvent | Signal): void {
    try {
        socket.send(JSON.stringify(message));
    } catch {
        // The socket closed meanwhile; its close handler tidies up.
    }
}

/**
 * Closes the connections of quest givers following a job that ended, once they have had `graceMs` to close them
 * themselves, having read the end; those they closed are left as they are. The quest giver closes first because workerd
 * drops a hibernating WebSocket's connection at once only when the other side started the close. When the server starts
 * it, outside that socket's own events, the connection stays open until the Durable Object hibernates, which a pool
 * with a worker's heartbeats coming in never does, and a client that waits for the server to drop it, as Node's does,
 * never ends.
 */
function closeWhenLeft(sockets: WebSocket[], graceMs: number): void {
    if (sockets.length === 0) return;
    setTimeout(() => {
        for (const socket of sockets) if (socket.readyState === open) close(socket, 1000, "The job ended.");
    }, graceMs);
}

function close(socket: WebSocket, code: number, reason: string): void {
    try {
        socket.close(code, reason);
    } catch {
        // Already closed.
    }
}

function seconds(value: string | undefined, fallback: number): number {
    const parsed = Number(value);
    return value !== undefined && Number.isFinite(parsed) && parsed > 0 ? parsed : fallback;
}
