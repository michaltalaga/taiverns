// A tAIvern's peons as the dashboard counts them: those whose keys have joined it (CONTEXT.md, decision 60), and of those,
// the ones connected now. The board knows only the peons that have connected to it, including those that have left it
// since, and nothing of a peon that has joined but never connected, so its list alone can't say how many peons a tAIvern has.

import type { Key, WorkerStatus } from "@taiverns/shared";

/** The peons whose keys have joined the tAIvern and aren't revoked, connected or not: those it hands quests to. */
export function joinedPeons(keys: readonly Key[], poolId: string): Key[] {
    return keys.filter((key) => key.role === "worker" && key.revokedAt === null && (key.pools ?? []).includes(poolId));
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
