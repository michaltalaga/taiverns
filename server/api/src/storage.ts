// What a pool's board deletes from its store (DESIGN.md, "Files", "Deleting files"; CONTEXT.md, decision 61): the files
// that nothing names any more, once their time has passed. A job names its inputs and outputs for a while after it ends,
// a model version its files until a while after it is removed, an upload link its file until it expires, and a file that
// came while nothing else named it names itself for a day after it came. The board's alarm deletes what is due, a few
// files at a time, and wakes again for the rest. It knows nothing of Cloudflare: it reaches the store through a
// FileStore its provider opens, whatever the kind (store-providers.ts).

import type { FileCount, KeepTimes, KeptFile, PoolStorage, Sha256, StorageProblem } from "@taiverns/shared";
import { keepInputsDefaultSeconds, keepModelFilesDefaultSeconds, keepOutputsDefaultSeconds, keepUnusedSeconds, storageShown } from "@taiverns/shared";
import type { AlarmScheduler, Clock } from "./board";
import type { BoardStore, DeletedFileRow, JobRow, KeptFileRow, StorageStateRow, StoreConfig, StoreConfigRow } from "./board-store";
import { BoardError } from "./errors";
import { type FileStore, sha256OfBytes } from "./file-store";
import { storePlace } from "./store-providers";

/** How the board reaches its store, whatever the kind: opens it, and renews the access of one whose tokens expire. */
export interface StoreOpener {
    open(config: StoreConfig): FileStore;
    fresh<C extends StoreConfig>(config: C): Promise<C>;
}

/** At most this many files deleted in one wake, within the requests a Cloudflare Worker may make in one; fewer in a store whose delete takes more than one request. */
export const deleteBatch = 25;
/** At most this many uploads in parts aborted in one wake. */
export const abortBatch = 10;
/** A wake that left files due wakes again this soon. */
export const againMs = 1000;
/**
 * A sweep that left nothing due waits at least this long for the next, so that files falling due one after another go
 * together: each sweep reads every file the pool holds. Something that wants a sweep now, as a deleted job, still gets one.
 */
export const sweepGapMs = 60 * 60 * 1000;
/** A store that refused, or a bucket another pool marked, is tried again this much later. */
export const retryMs = 60 * 60 * 1000;
/** The board deletes only once its mark has been in the bucket this long, for any other pool sharing the bucket to have put its own there. */
export const claimSettleMs = 24 * 60 * 60 * 1000;
/** A deleted file is remembered this long, to say it is gone rather than not found. */
export const rememberDeletedMs = 365 * 24 * 60 * 60 * 1000;

const dayMs = 24 * 60 * 60 * 1000;

/** Where a file's bytes are in the pool's store. */
export function fileKey(sha256: Sha256): string {
    return `files/${sha256}`;
}

/** Where the pools that delete from a bucket put their marks. */
export const claimPrefix = "taiverns/claims/";

export function claimKey(claimId: string): string {
    return `${claimPrefix}${claimId}`;
}

export class StorageCleanup {
    /** The files whose bytes are being deleted now, each with its delete: an upload of one waits for it, so that its bytes go after. */
    private readonly deleting = new Map<Sha256, Promise<void>>();
    /** The store's access being renewed, which every call that needs it meanwhile waits for, rather than renewing it again. */
    private renewing: Promise<StoreConfigRow | null> | null = null;

    constructor(private readonly store: BoardStore, private readonly clock: Clock, private readonly alarm: AlarmScheduler, private readonly stores: StoreOpener) {}

    /** The store connected, with its access renewed if it would soon end, and kept so; null while none is. */
    async freshConfig(): Promise<StoreConfigRow | null> {
        this.renewing ??= (async () => {
            const config = await this.store.getStoreConfig();
            if (config === null) return null;
            const fresh = await this.stores.fresh(config);
            // Kept only for the store it was renewed for: one connected meanwhile has its own.
            if (fresh !== config && (await this.store.getStoreConfig())?.connectedAt === config.connectedAt) await this.store.putStoreConfig(fresh);
            return fresh;
        })().finally(() => {
            this.renewing = null;
        });
        return this.renewing;
    }

    /** The times that apply to the pool: its owner's, or else the server's. */
    async times(): Promise<KeepTimes> {
        const settings = await this.store.getSettings();
        return {
            inputsSeconds: settings.keepInputsSeconds ?? keepInputsDefaultSeconds,
            outputsSeconds: settings.keepOutputsSeconds ?? keepOutputsDefaultSeconds,
            modelFilesSeconds: settings.keepModelFilesSeconds ?? keepModelFilesDefaultSeconds,
            unusedSeconds: keepUnusedSeconds,
        };
    }

    /** Until when the store keeps an ended job's inputs and outputs, unless something else names them; null while it is open. */
    async keptUntil(job: JobRow): Promise<{ inputs: number; outputs: number } | null> {
        if (job.endedAt === null) return null;
        const times = await this.times();
        const from = Math.max(job.endedAt, (await this.store.getStorageState()).since);
        return { inputs: from + times.inputsSeconds * 1000, outputs: from + times.outputsSeconds * 1000 };
    }

    /** A pool whose store holds no mark of its own yet, as one made before files were deleted, wakes to put it there, so that another pool sharing the bucket sees it. */
    async wakeIfUnmarked(): Promise<void> {
        const config = await this.store.getStoreConfig();
        if (config !== null && (await this.store.getStorageState()).claimedStore !== storePlace(config)) await this.wakeBy(this.clock.now());
    }

    /** Something may be due at `at`: the board sweeps its store then, or before, while the pool has one. */
    async wakeBy(at: number): Promise<void> {
        if ((await this.store.getStoreConfig()) === null) return;
        await this.sweepBy(at);
        await this.alarm.wakeAt(at, false);
    }

    /** When the board sweeps its store next; null while nothing will be due. */
    async nextSweep(): Promise<number | null> {
        return (await this.store.getStorageState()).sweepAt;
    }

    /**
     * Sweeps the store if a sweep is due, and keeps when the next is. A wake for anything else, as a lease running out,
     * reads nothing more. One that fails for a reason the sweep doesn't handle is tried again later, as a refusal is.
     */
    async sweepIfDue(): Promise<void> {
        const now = this.clock.now();
        const due = await this.nextSweep();
        if (due === null || due > now) return;
        // Taken now, so that anything due meanwhile, while the store answers, keeps its own time.
        await this.putSweepAt(null);
        let next: number | null = now + retryMs;
        try {
            next = await this.sweep();
        } finally {
            await this.sweepBy(next);
        }
    }

    /** Waits for the delete of the file's bytes, if one is under way. */
    async settled(sha256: Sha256): Promise<void> {
        await this.deleting.get(sha256);
    }

    /** The file, if the pool deleted it from its store in the last year: whenever the sweep last forgot older ones. */
    async deleted(sha256: Sha256): Promise<DeletedFileRow | null> {
        const file = await this.store.deletedFile(sha256);
        return file !== null && file.deletedAt >= this.clock.now() - rememberDeletedMs ? file : null;
    }

    /**
     * Deletes what is due, at most `deleteBatch` files, and aborts the uploads in parts whose links expired; returns when to
     * wake for it next, or null for nothing to wait for. A store that refuses is noted, for the owner to see, and tried
     * again later; nothing is deleted from a bucket another pool marked as its own too.
     */
    async sweep(): Promise<number | null> {
        const now = this.clock.now();
        const config = await this.store.getStoreConfig();
        // With no store, an upload in parts can't be aborted: its link is only forgotten.
        await this.store.deleteUploadsExpiredBy(now, config !== null);
        if (config === null) return null;
        await this.store.pruneDeletedFiles(now - rememberDeletedMs);
        try {
            const fresh = (await this.freshConfig()) ?? config;
            return await this.sweepStore(this.stores.open(fresh), storePlace(fresh), now);
        } catch (error) {
            if (!(error instanceof BoardError)) throw error;
            await this.setProblem({ code: "storeUnreachable", message: error.message, at: instant(now) });
            return now + retryMs;
        }
    }

    private async sweepStore(bucket: FileStore, place: string, now: number): Promise<number | null> {
        let state = await this.store.getStorageState();
        if (state.claimedStore !== place) state = await this.claim(bucket, place, now);
        for (const upload of await this.store.listExpiredMultipartUploads(now, abortBatch)) {
            await bucket.abortUpload(upload.objectKey, upload.multipartId!);
            await this.store.deleteUpload(upload.tokenHash);
        }
        const times = await this.times();
        let deletesFrom = state.claimedAt! + claimSettleMs;
        let more = false;
        if (now >= deletesFrom) {
            // Within the requests one wake may make, whatever a store's delete takes.
            const batch = Math.max(1, Math.floor(deleteBatch / bucket.requestsPerDelete));
            const due = await this.store.listKeptFiles({ times, since: state.since, sha256: null, dueBy: now, limit: batch + 1 });
            if (due.length > 0) {
                const marks = await bucket.list(claimPrefix);
                const own = claimKey(state.claimId);
                const others = marks.filter((key) => key !== own);
                if (others.length > 0) {
                    await this.setProblem({ code: "sharedBucket", message: sharedBucket(others), at: instant(now) });
                    return now + retryMs;
                }
                if (marks.includes(own)) {
                    for (const file of due.slice(0, batch)) if (!(await this.delete(bucket, place, file.sha256, times, state.since, now))) break;
                    more = due.length > batch;
                } else {
                    // Its mark went, as when someone deleted it by hand: it goes back, and the day starts again.
                    deletesFrom = (await this.claim(bucket, place, now)).claimedAt! + claimSettleMs;
                }
            }
        }
        await this.setProblem(null);
        if (more) return now + againMs;
        const [next] = await this.store.listKeptFiles({ times, since: state.since, sha256: null, dueBy: null, limit: 1 });
        const nextFile = next?.keptUntil == null ? null : Math.max(next.keptUntil, deletesFrom, now + sweepGapMs);
        return earliest(nextFile, await this.store.nextMultipartExpiry());
    }

    /**
     * Deletes the file if it is still due, as read again just before it goes, since what names it may have changed while
     * the bucket answered for the files before it. The pool forgets it first, so that nothing counts on it while its bytes
     * go, and holds it again if the bucket refuses. False when the pool's store changed meanwhile, and nothing more goes.
     */
    private async delete(bucket: FileStore, place: string, sha256: Sha256, times: KeepTimes, since: number, now: number): Promise<boolean> {
        const config = await this.store.getStoreConfig();
        if (config === null || storePlace(config) !== place) return false;
        const [file] = await this.store.listKeptFiles({ times, since, sha256, dueBy: now, limit: 1 });
        if (file === undefined) return true;
        const forgotten = await this.store.forgetFile(sha256, now, file.keptFor);
        if (forgotten === null) return true;
        const deletion = bucket.delete(fileKey(sha256));
        this.deleting.set(sha256, deletion.then(nothing, nothing));
        try {
            await deletion;
        } catch (error) {
            await this.store.restoreFile(forgotten, now);
            throw error;
        } finally {
            this.deleting.delete(sha256);
        }
        return true;
    }

    /** Puts the board's mark in the bucket, which then counts the day from now. */
    private async claim(bucket: FileStore, place: string, now: number): Promise<StorageStateRow> {
        const { claimId } = await this.store.getStorageState();
        const bytes = new TextEncoder().encode(`A tAIvern's mark, put ${instant(now)}: that tAIvern deletes the files of this bucket it no longer names, and only while no other tAIvern's mark is here.\n`);
        await bucket.put(claimKey(claimId), new Blob([bytes]).stream(), await sha256OfBytes(bytes), bytes.length);
        const claimed = { ...(await this.store.getStorageState()), claimedStore: place, claimedAt: now };
        await this.store.putStorageState(claimed);
        return claimed;
    }

    /**
     * The pool's store went, or another took its place: the board's mark leaves the old one, as far as the old one lets it,
     * and goes in the next one at the next wake.
     */
    async storeLeft(old: StoreConfigRow): Promise<void> {
        const state = await this.store.getStorageState();
        await this.store.putStorageState({ ...state, claimedStore: null, claimedAt: null, problem: null });
        if (state.claimedStore !== storePlace(old)) return;
        try {
            await this.stores.open(await this.stores.fresh(old)).delete(claimKey(state.claimId));
        } catch {
            // The store refused, or can't be reached: its owner may delete the mark by hand.
        }
    }

    /** The pool's store as its owner sees it: the times, what it holds, what goes soon and what went. */
    async view(): Promise<PoolStorage> {
        const now = this.clock.now();
        const times = await this.times();
        const state = await this.store.getStorageState();
        const config = await this.store.getStoreConfig();
        const kept = (await this.store.listKeptFiles({ times, since: state.since, sha256: null, dueBy: null, limit: null })).filter((file): file is KeptFileRow & { keptUntil: number } => file.keptUntil !== null);
        const dueBy = (at: number) => count(kept.filter((file) => file.keptUntil <= at));
        const claimed = config !== null && state.claimedStore === storePlace(config) && state.claimedAt !== null;
        return {
            times,
            held: await this.store.fileTotals(),
            due: { day: dueBy(now + dayMs), week: dueBy(now + 7 * dayMs) },
            next: kept.slice(0, storageShown).map((file): KeptFile => ({ sha256: file.sha256, size: file.size, keptFor: file.keptFor, at: instant(file.keptUntil) })),
            deleted: { files: state.deletedFiles, bytes: state.deletedBytes },
            recent: (await this.store.listDeletedFiles(storageShown)).map((file): KeptFile => ({ sha256: file.sha256, size: file.size, keptFor: file.keptFor, at: instant(file.deletedAt) })),
            deletesFrom: claimed ? instant(state.claimedAt! + claimSettleMs) : null,
            problem: config === null ? null : state.problem,
        };
    }

    /** The next sweep comes by `at`, or sooner if one already was. */
    private async sweepBy(at: number | null): Promise<void> {
        await this.putSweepAt(earliest(await this.nextSweep(), at));
    }

    private async putSweepAt(sweepAt: number | null): Promise<void> {
        await this.store.putStorageState({ ...(await this.store.getStorageState()), sweepAt });
    }

    private async setProblem(problem: StorageProblem | null): Promise<void> {
        const state = await this.store.getStorageState();
        if (JSON.stringify(state.problem) !== JSON.stringify(problem)) await this.store.putStorageState({ ...state, problem });
    }
}

/** What a read of a file the pool deleted is told: when it went, and why. */
export function goneMessage(file: DeletedFileRow): string {
    const why = {
        input: "the jobs that had it as an input had ended longer ago than the pool keeps inputs",
        output: "the jobs that handed it back had ended longer ago than the pool keeps outputs",
        deleted: "the jobs that named it were deleted, with their input and loot",
        model: "the model versions that named it had been removed longer ago than the pool keeps their files",
        unused: "no job or model version named it in the day after it came",
    }[file.keptFor];
    return `The pool deleted the file ${file.sha256} from its store at ${instant(file.deletedAt)}: ${why}. The jobs that name it keep its sha256, but can't be replayed from the store; uploading it again holds it again.`;
}

function sharedBucket(others: readonly string[]): string {
    return `Another pool marked this bucket as its own too (${others.join(", ")}), so nothing is deleted from it: a file this pool no longer names may be the other's. Give each pool a bucket of its own; or, if no other pool uses this one any more, delete ${others.length === 1 ? "that object" : "those objects"} from the bucket.`;
}

function count(files: readonly KeptFileRow[]): FileCount {
    return { files: files.length, bytes: files.reduce((total, file) => total + file.size, 0) };
}

export function earliest(a: number | null, b: number | null): number | null {
    return a === null ? b : b === null ? a : Math.min(a, b);
}

function instant(milliseconds: number): string {
    return new Date(milliseconds).toISOString();
}

function nothing(): void {}
