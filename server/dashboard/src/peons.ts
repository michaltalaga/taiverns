// A tAIvern's peons as the dashboard counts and orders them: those whose keys have joined it (CONTEXT.md, decision 60), and of those,
// the ones connected now. The board knows only the peons that have connected to it, including those that have left it
// since, and nothing of a peon that has joined but never connected, so its list alone can't say how many peons a tAIvern has.

import type { JobSummary, Key, WorkerStatus } from "@taiverns/shared";

/** The peons whose keys have joined the tAIvern and aren't revoked, connected or not: those it hands quests to. */
export function joinedPeons(keys: readonly Key[], poolId: string): Key[] {
    return keys.filter((key) => key.role === "worker" && key.revokedAt === null && (key.pools ?? []).includes(poolId));
}

/**
 * The board's workers that serve the tAIvern: those that have joined it, and any connected one, before the list of keys
 * shows that it joined. Left out are those that have left it or were deleted, which the board keeps for its quests' history.
 */
export function servingPeons<T extends Pick<WorkerStatus, "id" | "activity">>(keys: readonly Key[], workers: readonly T[], poolId: string): T[] {
    const joined = new Set(joinedPeons(keys, poolId).map((key) => key.id));
    return workers.filter((worker) => worker.activity !== "offline" || joined.has(worker.id));
}

/** Whether a user can control a peon from the dashboard now, as on its machine (CONTEXT.md, decision 84), or why not. */
export type PeonControl = "ready" | "notYours" | "offline" | "connecting" | "needsUpdate";

export function peonControl(worker: Pick<WorkerStatus, "accountId" | "activity" | "servesPage">, accountId: string): PeonControl {
    if (worker.accountId !== accountId) return "notYours";
    if (worker.activity === "offline" || worker.activity === "connecting") return worker.activity;
    return worker.servesPage ? "ready" : "needsUpdate";
}

/** How many peons have joined a tAIvern, how many of them are connected, and how many are on one of its quests. */
export interface PeonCounts {
    joined: number;
    online: number;
    working: number;
}

/**
 * Counts a tAIvern's peons from its list of keys and its board's workers. A connected peon counts as joined even before
 * the list of keys, which is refreshed less often than the board, shows that it joined.
 */
export function peonCounts(keys: readonly Key[], workers: readonly Pick<WorkerStatus, "id" | "activity">[], poolId: string): PeonCounts {
    const online = workers.filter((worker) => worker.activity !== "offline");
    const joined = new Set([...joinedPeons(keys, poolId).map((key) => key.id), ...online.map((worker) => worker.id)]);
    return { joined: joined.size, online: online.length, working: online.filter((worker) => worker.activity === "working").length };
}

/** The memory of all a peon's GPUs together: what the dashboard ranks peons by, since it says which models a peon can run. None for one with no GPU, or that hasn't said yet. */
export function gpuMemoryGb(worker: Pick<WorkerStatus, "machine">): number {
    return (worker.machine?.gpus ?? []).reduce((total, gpu) => total + gpu.vramTotalGb, 0);
}

/**
 * A tAIvern's peons in an order that holds still while they work: connected before offline, then the most GPU memory
 * first, then by name. The board's own order follows what each peon is doing, which changes from one refresh to the next.
 */
export function byPower<T extends Pick<WorkerStatus, "id" | "activity" | "machine">>(workers: readonly T[], nameOf: (id: string) => string): T[] {
    const offline = (worker: T) => Number(worker.activity === "offline");
    return [...workers].sort((a, b) =>
        offline(a) - offline(b) ||
        gpuMemoryGb(b) - gpuMemoryGb(a) ||
        nameOf(a.id).localeCompare(nameOf(b.id)) ||
        a.id.localeCompare(b.id)
    );
}

/** The peon a quest's row names: the one on it now, or, once it has ended, the one that ran its last try. None while it waits, even for another try. */
export function questPeon(job: Pick<JobSummary, "worker" | "lastWorker" | "endedAt">): string | null {
    return job.worker ?? (job.endedAt === null ? null : job.lastWorker);
}

/**
 * The peons a tAIvern's history can be shown by, by name: those that have joined it, and those its board has seen, which
 * may since have left it but still ran its quests.
 */
export function historyPeons(keys: readonly Key[], workers: readonly Pick<WorkerStatus, "id">[], poolId: string, nameOf: (id: string) => string): string[] {
    const ids = new Set([...joinedPeons(keys, poolId).map((key) => key.id), ...workers.map((worker) => worker.id)]);
    return [...ids].sort((a, b) => nameOf(a).localeCompare(nameOf(b)) || a.localeCompare(b));
}

/** The peons that what a deleted peon ran may move to: its user's others that have joined the tAIvern. */
export function peonsToMoveTo(keys: readonly Key[], deleted: Pick<WorkerStatus, "id" | "accountId">, poolId: string): Key[] {
    return joinedPeons(keys, poolId).filter((key) => key.accountId === deleted.accountId && key.id !== deleted.id);
}

/** The user's peons that a machine paired again may take the place of: their peon keys that aren't revoked. */
export function replaceablePeons(keys: readonly Key[]): Key[] {
    return keys.filter((key) => key.role === "worker" && key.revokedAt === null);
}

/**
 * The peon a machine that asks to be paired, or that a deleted peon ran on, most likely is: the only one of the user's
 * peons named as the machine is, since a peon is named after its machine. None where none is, or where two are, as a machine's own peon and its peon in
 * Docker may be.
 */
export function pairedAgain(peons: readonly Key[], machine: string): Key | null {
    const named = peons.filter((key) => key.name.toLowerCase() === machine.toLowerCase());
    return named.length === 1 ? named[0]! : null;
}
