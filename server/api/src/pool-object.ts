// A pool's Durable Object: one per pool (tAIvern), named by the pool's id, so each pool's board handles one request at
// a time and each job goes to exactly one worker without locks (DESIGN.md, "The server"). It holds the Board, gives it
// SQLite storage, the hibernating WebSockets and the alarm, and answers the Cloudflare Worker's calls for the file routes
// and the directory's to close keys' connections.

import { type AccountStoreKind, type ClientEvent, closeCodes, type ErrorCode, type JobEvent, type ServerMessage, type Sha256, type Signal } from "@taiverns/shared";
import { DurableObject } from "cloudflare:workers";
import type { Principal } from "./auth";
import { type AlarmScheduler, Board, type Clock, type Connections, type NewUpload, systemClock } from "./board";
import type { DeletedFileRow, StoreConfigRow, StoreSignIn, UploadRow } from "./board-store";
import type { Env } from "./env";
import { BoardError } from "./errors";
import { handlePoolRequest, type WebSocketAcceptor } from "./pool-routes";
import type { FetchLike } from "./s3-store";
import { SqliteBoardStore } from "./sqlite-board-store";
import { SqliteFollows } from "./sqlite-follows";
import { StoreProviders } from "./store-providers";
import { realWait, retryTransient } from "./transient-retry";
import { parseClientMessage, parseWorkerMessage } from "./validate";
import { WorkerPages } from "./worker-pages";

/**
 * A worker's connection, or a client's (a quest giver's), over which it follows jobs (CONTEXT.md, decision 18). Each is
 * known by an id of its own: a key may have several clients' connections, one for each process that posts with it.
 */
type Attachment = { kind: "worker"; workerId: string; connectionId: string } | { kind: "client"; principal: Principal; connectionId: string };

const open = 1;
const workerTag = (workerId: string) => `worker:${workerId}`;
const clientTag = (keyId: string) => `client:${keyId}`;
const connectionTag = (connectionId: string) => `connection:${connectionId}`;

export class PoolObject extends DurableObject<Env> implements WebSocketAcceptor {
    /** The board's clock. Tests swap it for one they move by hand. */
    clock: Clock = systemClock;
    /** How the pool reaches its store, and the provider of an account being connected. Tests swap it for a fake one. */
    fetcher: FetchLike = (request) => fetch(request);
    private readonly board: Board;
    private readonly stores: StoreProviders;
    private readonly pages: WorkerPages;
    /** The sign-ins whose browsers are back and being ended, by their state. */
    private readonly signIns = new Map<string, Promise<StoreSignIn>>();

    constructor(ctx: DurableObjectState, env: Env) {
        super(ctx, env);
        const settings = { leaseMs: seconds(env.LEASE_SECONDS, 60) * 1000 };
        const clock = { now: () => this.clock.now() };
        this.stores = new StoreProviders(env, retryTransient((request) => this.fetcher(request), realWait), () => this.clock.now());
        const store = new SqliteBoardStore(ctx.storage.sql);
        const connections = new SocketConnections(ctx, new SqliteFollows(ctx.storage.sql));
        this.board = new Board(store, clock, connections, new StorageAlarm(ctx.storage), settings, this.stores);
        this.pages = new WorkerPages(store, connections);
        void ctx.blockConcurrencyWhile(() => this.board.storage.wakeIfUnmarked());
    }

    override async fetch(request: Request): Promise<Response> {
        return handlePoolRequest(request, this.board, this, this.stores, this.pages);
    }

    override async alarm(): Promise<void> {
        await this.board.expire();
    }

    async acceptWorker(workerId: string, accountId: string): Promise<Response> {
        for (const old of this.ctx.getWebSockets(workerTag(workerId))) close(old, closeCodes.replaced, "Another peon connected with this peon's key, and took its place.");
        const [client, server] = Object.values(new WebSocketPair()) as [WebSocket, WebSocket];
        const connectionId = crypto.randomUUID();
        this.ctx.acceptWebSocket(server, [workerTag(workerId)]);
        server.serializeAttachment({ kind: "worker", workerId, connectionId } satisfies Attachment);
        await this.board.connectWorker(workerId, accountId, connectionId);
        return new Response(null, { status: 101, webSocket: client });
    }

    /** A client's connection, which follows nothing until it says which jobs it follows. Its key may have others. */
    async acceptClient(principal: Principal): Promise<Response> {
        const [client, server] = Object.values(new WebSocketPair()) as [WebSocket, WebSocket];
        const connectionId = crypto.randomUUID();
        this.ctx.acceptWebSocket(server, [clientTag(principal.keyId), connectionTag(connectionId)]);
        server.serializeAttachment({ kind: "client", principal, connectionId } satisfies Attachment);
        return new Response(null, { status: 101, webSocket: client });
    }

    override async webSocketMessage(socket: WebSocket, message: string | ArrayBuffer): Promise<void> {
        const attachment = socket.deserializeAttachment() as Attachment;
        const text = typeof message === "string" ? message : new TextDecoder().decode(message);
        try {
            if (attachment.kind === "worker") await this.board.workerMessage(attachment.workerId, attachment.connectionId, parseWorkerMessage(text));
            else await this.clientMessage(attachment.principal, attachment.connectionId, text);
        } catch (error) {
            if (!(error instanceof BoardError)) throw error;
            const refusal = { code: error.code, message: error.message };
            if (attachment.kind === "worker") send(socket, { type: "error", ...refusal } satisfies ServerMessage);
            else send(socket, { type: "error", jobId: null, ...refusal } satisfies ClientEvent);
        }
    }

    override async webSocketClose(socket: WebSocket): Promise<void> {
        await this.closed(socket);
    }

    override async webSocketError(socket: WebSocket): Promise<void> {
        await this.closed(socket);
    }

    // The file routes run in the Cloudflare Worker, and call these.

    /**
     * The store the pool's owner connected, with access good for a while yet; null while it has none. Its refusal to
     * renew the access comes back as such, since an error loses its kind on its way out of the Durable Object.
     */
    async storeConfig(): Promise<{ config: StoreConfigRow | null } | { refusal: { code: ErrorCode; message: string } }> {
        try {
            return { config: await this.board.storeConfig() };
        } catch (error) {
            if (error instanceof BoardError) return { refusal: { code: error.code, message: error.message } };
            throw error;
        }
    }

    /**
     * Ends the owner's sign-in to an account for the pool's store, once the provider sent their browser back with the
     * state and a code, or an error: redeems the code, makes the pool's folder there, checks it takes a file and gives it
     * back, and connects it in place of any store before.
     */
    async finishStoreSignIn(poolId: string, kind: AccountStoreKind, state: string, answer: { code: string } | { error: string }): Promise<StoreSignIn> {
        // A browser may come back twice with one state, as when Accept is clicked twice: the second waits for the first, and is told how it went.
        let signIn = this.signIns.get(state);
        if (signIn === undefined) {
            signIn = this.signIn(poolId, kind, state, answer).finally(() => this.signIns.delete(state));
            this.signIns.set(state, signIn);
        }
        return signIn;
    }

    private async signIn(poolId: string, kind: AccountStoreKind, state: string, answer: { code: string } | { error: string }): Promise<StoreSignIn> {
        const authorization = await this.board.storeAuthorization(state);
        if (authorization === null || authorization.kind !== kind) return { connected: false, message: "The sign-in is unknown, or more than ten minutes old: start it again from the tAIvern's Storage tab." };
        if (authorization.outcome !== null) return authorization.outcome;
        let outcome: StoreSignIn;
        if ("error" in answer) outcome = { connected: false, message: `The provider didn't sign the tAIvern in: ${answer.error}` };
        else {
            try {
                await this.board.connectStore(await this.stores.connect(kind, answer.code, authorization.redirectUri, poolId));
                outcome = { connected: true };
            } catch (error) {
                if (!(error instanceof BoardError)) throw error;
                outcome = { connected: false, message: error.message };
            }
        }
        await this.board.endStoreAuthorization(state, outcome);
        return outcome;
    }

    async holdsFile(sha256: Sha256): Promise<boolean> {
        return this.board.holdsFile(sha256);
    }

    /** The file, if the pool deleted it from its store in the last year: when, and why. */
    async deletedFile(sha256: Sha256): Promise<DeletedFileRow | null> {
        return this.board.storage.deleted(sha256);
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

    // The directory calls these when keys are revoked or their account leaves the pool, when a worker key's pools change, and when one worker's runs go to another.

    async closeConnections(keyIds: string[], reason: string): Promise<void> {
        await this.board.closeConnections(keyIds, reason);
    }

    async workerPools(workerId: string, pools: string[], serves: boolean): Promise<void> {
        await this.board.workerPools(workerId, pools, serves);
    }

    async moveRuns(from: string, to: string): Promise<void> {
        await this.board.moveRuns(from, to);
    }

    private async clientMessage(principal: Principal, connectionId: string, text: string): Promise<void> {
        const message = parseClientMessage(text);
        switch (message.type) {
            case "follow":
                return this.board.follow(principal, connectionId, message.jobs, message.serve ?? false);
            case "unfollow":
                return this.board.unfollow(connectionId, message.jobs);
            case "signal":
                return this.board.signalFromClient(connectionId, message);
        }
    }

    private async closed(socket: WebSocket): Promise<void> {
        const attachment = socket.deserializeAttachment() as Attachment;
        if (attachment.kind === "worker") {
            this.pages.disconnected(attachment.workerId);
            await this.board.disconnectWorker(attachment.workerId, attachment.connectionId);
        }
        close(socket, 1000, "Closed.");
        // Closed first, so that it no longer counts among the jobs' serving connections.
        if (attachment.kind === "client") await this.board.connectionClosed(attachment.connectionId);
    }
}

class SocketConnections implements Connections {
    constructor(private readonly ctx: DurableObjectState, private readonly follows: SqliteFollows) {}

    isWorkerConnected(workerId: string): boolean {
        return this.open(workerTag(workerId)).length > 0;
    }

    sendToWorker(workerId: string, message: ServerMessage): boolean {
        const sockets = this.open(workerTag(workerId));
        for (const socket of sockets) send(socket, message);
        return sockets.length > 0;
    }

    closeKey(keyId: string, reason: string): string[] {
        for (const socket of this.ctx.getWebSockets(workerTag(keyId))) close(socket, closeCodes.removed, reason);
        const served = new Set<string>();
        for (const socket of this.ctx.getWebSockets(clientTag(keyId))) {
            for (const jobId of this.follows.drop((socket.deserializeAttachment() as Attachment).connectionId)) served.add(jobId);
            close(socket, closeCodes.removed, reason);
        }
        return [...served];
    }

    follow(connectionId: string, jobId: string, serving: boolean): void {
        this.follows.put(connectionId, jobId, serving);
    }

    unfollow(connectionId: string, jobIds: readonly string[]): string[] {
        return this.follows.remove(connectionId, jobIds);
    }

    connectionClosed(connectionId: string): string[] {
        return this.follows.drop(connectionId);
    }

    servesOn(connectionId: string, jobId: string): boolean {
        return this.follows.serves(connectionId, jobId);
    }

    sendToConnection(connectionId: string, event: ClientEvent): void {
        for (const socket of this.open(connectionTag(connectionId))) send(socket, event);
    }

    isFollowed(jobId: string): boolean {
        return this.following(jobId, false).length > 0;
    }

    sendToFollowers(jobId: string, event: JobEvent): void {
        for (const socket of this.following(jobId, false)) send(socket, event);
    }

    endFollowing(jobId: string): void {
        this.follows.forget(jobId);
    }

    isServing(jobId: string): boolean {
        return this.following(jobId, true).length > 0;
    }

    sendToServing(jobId: string, signal: Signal): boolean {
        const sockets = this.following(jobId, true);
        for (const socket of sockets) send(socket, signal);
        return sockets.length > 0;
    }

    /**
     * The open sockets of the connections that follow the job, or serve it. A connection with no socket at all went without
     * a close, as when the object started again and dropped its connections: what it followed goes.
     */
    private following(jobId: string, servingOnly: boolean): WebSocket[] {
        const sockets: WebSocket[] = [];
        for (const connectionId of this.follows.connections(jobId, servingOnly)) {
            const found = this.ctx.getWebSockets(connectionTag(connectionId));
            if (found.length === 0) this.follows.drop(connectionId);
            else sockets.push(...found.filter((socket) => socket.readyState === open));
        }
        return sockets;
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

function send(socket: WebSocket, message: ServerMessage | ClientEvent): void {
    try {
        socket.send(JSON.stringify(message));
    } catch {
        // The socket closed meanwhile; its close handler tidies up.
    }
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
