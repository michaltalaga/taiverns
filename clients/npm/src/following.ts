// One WebSocket to the pool for all the jobs a client follows (CONTEXT.md, decision 18): `GET /pools/{pool}/events`. It
// opens when the client first follows a job, says which jobs it follows, serving the files of some, and hands each event
// to the job's followers. Should it drop, it opens again and says so again, and the server answers each job with its
// state then. It closes once the client follows nothing. It mirrors Taiverns.Client's Following.

import { setTimeout as delay } from "node:timers/promises";
import { type ClientEvent, type ClientMessage, type Json, maxFollowedAtOnce } from "@taiverns/shared";
import type { Api, Messages } from "./api";

/** How long the client waits before it opens its connection again, when it dropped or couldn't be opened. */
export const reconnectMs = 1000;

/** One that follows a job: `events`, or the client serving the job's files. */
export interface Follower {
    /** Whether it serves the job's files, and so takes the worker's signals for it. */
    readonly serve: boolean;
    /** The job's events, the worker's signals for it, or the server's refusal to follow it, after which nothing more comes. */
    event(event: ClientEvent): void;
    /** The connection couldn't be opened. The client tries again after a while, unless no one follows anything by then. */
    connectFailed(error: unknown): void;
}

export class Following {
    /** The followers of each job, in the order they came. */
    private readonly followers = new Map<string, Set<Follower>>();
    private messages: Messages | null = null;
    private stopping: AbortController | null = null;

    constructor(private readonly api: Api) {}

    /** Follows the job for the follower, until the function returned is called. The connection's answer to it is the job's state now. */
    follow(jobId: string, follower: Follower): () => void {
        const followers = this.followers.get(jobId) ?? new Set<Follower>();
        this.followers.set(jobId, followers);
        followers.add(follower);
        this.send({ type: "follow", jobs: [jobId], serve: serves(followers) });
        this.start();
        return () => this.leave(jobId, follower);
    }

    /** Sends one of the worker's signals on, to the worker holding the attempt. Dropped while the connection is down: the worker hears the client is away. */
    signal(jobId: string, attempt: number, signal: Json): void {
        this.send({ type: "signal", jobId, attempt, signal });
    }

    private leave(jobId: string, follower: Follower): void {
        const followers = this.followers.get(jobId);
        if (followers === undefined || !followers.delete(follower)) return;
        if (followers.size === 0) {
            this.followers.delete(jobId);
            if (this.followers.size === 0) this.stopping?.abort();
            else this.send({ type: "unfollow", jobs: [jobId] });
        } else if (follower.serve && !serves(followers)) this.send({ type: "follow", jobs: [jobId], serve: false });
    }

    private start(): void {
        if (this.stopping !== null) return;
        const stopping = new AbortController();
        this.stopping = stopping;
        void this.run(stopping.signal).finally(() => {
            this.stopping = null;
            // Followed again while it was closing: it opens again.
            if (this.followers.size > 0) this.start();
        });
    }

    private async run(signal: AbortSignal): Promise<void> {
        while (!signal.aborted) {
            let messages: Messages;
            try {
                messages = await this.api.connect(this.api.poolPath("/events"), signal);
            } catch (error) {
                if (signal.aborted) return;
                for (const follower of this.everyFollower()) follower.connectFailed(error);
                if (!(await this.waited(signal))) return;
                continue;
            }
            this.messages = messages;
            try {
                this.followAll();
                for (let text = await messages.next(signal); text !== null; text = await messages.next(signal)) this.dispatch(text);
            } catch {
                // Stopped: the socket is closed.
                return;
            } finally {
                this.messages = null;
                messages.close();
            }
            if (!(await this.waited(signal))) return;
        }
    }

    /** Waits before opening the connection again; false when it is stopped, or no one follows anything any more. */
    private async waited(signal: AbortSignal): Promise<boolean> {
        if (this.followers.size === 0) return false;
        try {
            await delay(reconnectMs, undefined, { signal });
            return this.followers.size > 0;
        } catch {
            return false;
        }
    }

    /** Says every job it follows on a new connection, those it serves apart, in messages of at most `maxFollowedAtOnce`. */
    private followAll(): void {
        for (const serve of [true, false]) {
            const jobs = [...this.followers].filter(([, followers]) => serves(followers) === serve).map(([jobId]) => jobId);
            for (let start = 0; start < jobs.length; start += maxFollowedAtOnce) this.send({ type: "follow", jobs: jobs.slice(start, start + maxFollowedAtOnce), serve });
        }
    }

    private dispatch(text: string): void {
        const event = parseClientEvent(text);
        const jobId = event === null ? null : event.type === "state" || event.type === "end" ? event.job.id : event.jobId;
        const followers = jobId === null ? undefined : this.followers.get(jobId);
        if (event === null || jobId === null || followers === undefined) return;
        // After the end, or a refusal, the server no longer sends the job's events, so it is followed no more.
        if (event.type === "end" || event.type === "error") {
            this.followers.delete(jobId);
            if (this.followers.size === 0) this.stopping?.abort();
        }
        for (const follower of [...followers]) follower.event(event);
    }

    private everyFollower(): Follower[] {
        return [...this.followers.values()].flatMap((followers) => [...followers]);
    }

    private send(message: ClientMessage): void {
        try {
            this.messages?.socket.send(JSON.stringify(message));
        } catch {
            // The socket closed meanwhile; the next one says it all again.
        }
    }
}

function serves(followers: ReadonlySet<Follower>): boolean {
    return [...followers].some((follower) => follower.serve);
}

/** An event the server sent over the connection; null for what isn't one, as a newer server's kinds of message. */
export function parseClientEvent(text: string): ClientEvent | null {
    let event: unknown;
    try {
        event = JSON.parse(text);
    } catch {
        return null;
    }
    if (typeof event !== "object" || event === null) return null;
    const { type } = event as { type?: unknown };
    if (type === "state" || type === "end") return typeof (event as { job?: { id?: unknown } }).job?.id === "string" ? (event as ClientEvent) : null;
    if (type === "progress" || type === "signal" || type === "error") {
        const { jobId } = event as { jobId?: unknown };
        return typeof jobId === "string" || (type === "error" && jobId === null) ? (event as ClientEvent) : null;
    }
    return null;
}
