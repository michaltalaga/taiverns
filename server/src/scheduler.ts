// The innkeeper: which worker gets which job (DESIGN.md, "The innkeeper"). Pure functions over the board's rows.

import type { Machine, Requirements, WaitingReason } from "@taiverns/shared";
import type { JobRow, WorkerRow } from "./board-store";

/** Whether a worker can run a job: one of its plugins runs the job's kind, and its machine meets the job's requirements. */
export function canRun(worker: WorkerRow, job: JobRow): boolean {
    if (worker.plugins === null || worker.machine === null) return false;
    if (!worker.plugins.some((plugin) => plugin.kinds.includes(job.kind))) return false;
    return meetsRequirements(worker.machine, job.requirements);
}

/** Requirements are matched against the machine's totals: free memory changes from second to second, and a loaded model takes most of it (CONTEXT.md, decision 15). */
export function meetsRequirements(machine: Machine, requirements: Requirements): boolean {
    if (requirements.ramGb !== undefined && machine.ramTotalGb < requirements.ramGb) return false;
    if (requirements.gpu === undefined && requirements.vramGb === undefined) return true;
    const backends = requirements.gpu;
    const vramGb = requirements.vramGb ?? 0;
    return machine.gpus.some((gpu) => (backends === undefined || gpu.backends.some((backend) => backends.includes(backend))) && gpu.vramTotalGb >= vramGb);
}

/** What a job's model costs a worker before it can run: 0 when it is loaded (or the job needs none), 1 when it is on disk, 2 when it must be downloaded. */
export function modelCost(worker: WorkerRow, job: JobRow): number {
    if (job.model === null || job.model === worker.loadedModel) return 0;
    return worker.modelsOnDisk.includes(job.model) ? 1 : 2;
}

/** The order queued jobs wait in, before what each worker has loaded is weighed: interactive before batch, then the higher priority value, then the earlier posted. */
export function lineOrder(a: JobRow, b: JobRow): number {
    return compareKeys(lineKey(a), lineKey(b));
}

/** Why a queued job hasn't gone to any of these workers, which are the pool's connected ones. */
export function waitingReason(connected: readonly WorkerRow[], job: JobRow): WaitingReason {
    const registered = connected.filter((worker) => worker.plugins !== null && worker.machine !== null);
    if (registered.length === 0) return "noWorkers";
    const withPlugin = registered.filter((worker) => worker.plugins!.some((plugin) => plugin.kinds.includes(job.kind)));
    if (withPlugin.length === 0) return "noPlugin";
    return withPlugin.some((worker) => meetsRequirements(worker.machine!, job.requirements)) ? "busy" : "requirements";
}

export interface Offer {
    worker: WorkerRow;
    job: JobRow;
}

/**
 * Pairs free workers with queued jobs, each at most once, taking the best pair each time. A pair is better when, in turn:
 * 1. its job is interactive rather than batch;
 * 2. its model costs the worker less: loaded, then on disk, then to download (loading takes longer than a pass);
 * 3. its job's priority value is higher;
 * 4. its job was posted earlier;
 * 5. its worker has been free longer (`workers` come in that order).
 * Taking the best pair overall, rather than the best job for each worker in turn, sends a job to the worker that has its model.
 */
export function assign(workers: readonly WorkerRow[], jobs: readonly JobRow[]): Offer[] {
    const freeWorkers = [...workers];
    const queuedJobs = [...jobs];
    const offers: Offer[] = [];
    for (;;) {
        let best: { workerIndex: number; jobIndex: number; key: number[] } | null = null;
        for (const [workerIndex, worker] of freeWorkers.entries()) {
            for (const [jobIndex, job] of queuedJobs.entries()) {
                if (!canRun(worker, job)) continue;
                const key = [job.priority.class === "interactive" ? 0 : 1, modelCost(worker, job), -job.priority.value, job.seq, workerIndex];
                if (best === null || compareKeys(key, best.key) < 0) best = { workerIndex, jobIndex, key };
            }
        }
        if (best === null) return offers;
        const { workerIndex, jobIndex } = best;
        offers.push({ worker: freeWorkers[workerIndex]!, job: queuedJobs[jobIndex]! });
        freeWorkers.splice(workerIndex, 1);
        queuedJobs.splice(jobIndex, 1);
    }
}

function lineKey(job: JobRow): number[] {
    return [job.priority.class === "interactive" ? 0 : 1, -job.priority.value, job.seq];
}

function compareKeys(a: number[], b: number[]): number {
    for (let i = 0; i < a.length; i++) {
        const difference = a[i]! - b[i]!;
        if (difference !== 0) return difference;
    }
    return 0;
}
