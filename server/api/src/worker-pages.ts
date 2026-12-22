// A worker's own page, opened on the dashboard by the worker's own user, to see and control it as on its machine
// (CONTEXT.md, decision 84). The server knows nothing of the page: it checks whose worker it is, passes what the page asks
// over the worker's connection, and gives back the answer, which the worker sends over HTTP. A request waits in memory, for
// no longer than the call that made it: nothing is kept for a worker that is away.

import type { PageAnswer, PageRequest } from "@taiverns/shared";
import type { Principal } from "./auth";
import type { Connections } from "./board";
import type { BoardStore } from "./board-store";
import { BoardError } from "./errors";

/** How long a worker has to answer: a little longer than it gives itself, so that it says itself that it took too long. */
export const pageAnswerMs = 30_000;

/** Calls `done` once `ms` milliseconds have passed, unless stopped first by the function it returns. */
export type Timer = (ms: number, done: () => void) => () => void;

export const realTimer: Timer = (ms, done) => {
    const timer = setTimeout(done, ms);
    return () => clearTimeout(timer);
};

/** A request a worker hasn't answered yet; `end` gives its caller the answer, or why there is none. */
interface Waiting {
    workerId: string;
    end(outcome: PageAnswer | BoardError): void;
}

export class WorkerPages {
    private readonly waiting = new Map<string, Waiting>();

    constructor(private readonly store: Pick<BoardStore, "getWorker">, private readonly connections: Pick<Connections, "isWorkerConnected" | "sendToWorker">, private readonly timer: Timer = realTimer) {}

    /** Passes a request of the page to the worker, and gives its answer. Only the worker's own user may ask: not the pool's owner, and not an admin. */
    async ask(principal: Principal, workerId: string, request: PageRequest): Promise<PageAnswer> {
        const worker = await this.store.getWorker(workerId);
        if (worker === null) throw new BoardError("notFound", `There is no worker ${workerId} here.`);
        if (worker.accountId !== principal.accountId) throw new BoardError("forbidden", "A worker is controlled by its own user alone.");
        // Until it registers, it doesn't answer yet.
        if (!this.connections.isWorkerConnected(workerId) || worker.plugins === null) throw away("The worker is offline.");
        // One built before its page could be opened here ignores what it asks.
        if (!worker.servesPage) throw new BoardError("conflict", "The worker is too old to be controlled from here: update it.");
        const id = crypto.randomUUID();
        const answer = this.answerTo(id, workerId);
        if (!this.connections.sendToWorker(workerId, { type: "pageRequest", id, method: request.method, path: request.path, body: request.body ?? null })) this.end(id, away("The worker is offline."));
        return answer;
    }

    /** The worker's answer to a request, for whoever waits for it. */
    answer(workerId: string, id: string, answer: PageAnswer): void {
        if (this.waiting.get(id)?.workerId !== workerId) throw new BoardError("notFound", `Nobody waits for the answer ${id}.`);
        this.end(id, answer);
    }

    /** A connection of the worker's closed: unless another took its place, what it was asked goes unanswered. */
    disconnected(workerId: string): void {
        if (this.connections.isWorkerConnected(workerId)) return;
        for (const [id, { workerId: asked }] of [...this.waiting]) if (asked === workerId) this.end(id, away("The worker went offline before it answered."));
    }

    private answerTo(id: string, workerId: string): Promise<PageAnswer> {
        return new Promise((resolve, reject) => {
            const stop = this.timer(pageAnswerMs, () => this.end(id, away("The worker didn't answer in time.")));
            this.waiting.set(id, {
                workerId,
                end: (outcome) => {
                    stop();
                    if (outcome instanceof BoardError) reject(outcome);
                    else resolve(outcome);
                },
            });
        });
    }

    private end(id: string, outcome: PageAnswer | BoardError): void {
        const waiting = this.waiting.get(id);
        this.waiting.delete(id);
        waiting?.end(outcome);
    }
}

function away(message: string): BoardError {
    return new BoardError("workerAway", message);
}
