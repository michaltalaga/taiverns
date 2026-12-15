// The models a tAIvern's peons already hold that it doesn't have yet, for its owner to add one at a time or all at once
// (CONTEXT.md, decision 66). A peon knows its files by their hashes alone (decision 28), so what a model is comes from the
// other tAIverns the user belongs to: each one's board says which of its own model versions the peon holds, and each
// one's models say what those versions are. The dashboard reads only what the user's own key reads already, so no
// tAIvern learns of another's models through a peon.

import type { AddModelVersionRequest, BoardView, Model, ModelFile, ModelRef, ModelVersion, Pool, Sha256, WorkerStatus } from "@taiverns/shared";

/** One of the user's other tAIverns, as far as this tAIvern's peons go: those of them on its board, and its models they hold. */
export interface OtherPool {
    pool: Pool;
    /** Its board's peons that are this tAIvern's too, as its board shows them. */
    workers: WorkerStatus[];
    /** Its models, each with its current version. */
    models: Model[];
    /** Its versions those peons hold that aren't their model's current one. */
    older: ModelVersion[];
}

/** A model version a peon of this tAIvern holds, from another of the user's tAIverns, which this tAIvern doesn't have. */
export interface Offer {
    /** The version as the other tAIvern has it: its name, files, plugin and the rest, added here as they are. */
    version: ModelVersion;
    /** The tAIverns it comes from, with its number in each: several when they have it alike. */
    from: { pool: Pool; version: number }[];
    /** This tAIvern's peons that hold it, loaded or in their cache. */
    peons: WorkerStatus[];
    /** Its files with no URL that this tAIvern's store doesn't hold: they are in the other tAIvern's store, and it can't be added until this one holds them. */
    missing: ModelFile[];
    /** This tAIvern's model of the same name, whose current version has other files: adding the offer makes it that model's next version, and moves the name. */
    replaces: Model | null;
    /** Another offer has the same name, with other files. */
    rival: boolean;
}

/** Whether an offer can be added: this tAIvern can get each of its files. */
export const addable = (offer: Offer) => offer.missing.length === 0;

/** Whether "add all" adds an offer: it can be added, and moves no name, of this tAIvern's or of another offer's. */
export const addedWithAll = (offer: Offer) => addable(offer) && offer.replaces === null && !offer.rival;

/** The request that adds a version here just as it is elsewhere. */
export function copyRequest(version: ModelVersion): AddModelVersionRequest {
    return { plugin: version.plugin, pluginVersion: version.pluginVersion, kinds: version.kinds, files: version.files.map(({ role, sha256, size, url, path }) => ({ role, sha256, size, url, path })), requirements: version.requirements, licence: version.licence, defaults: version.defaults, source: version.source };
}

/** The model versions a peon holds, as a board says: loaded, or all its files in its cache. */
export function heldBy(worker: WorkerStatus): ModelRef[] {
    return worker.loadedModel === null || worker.modelsOnDisk.some((ref) => same(ref, worker.loadedModel!)) ? worker.modelsOnDisk : [worker.loadedModel, ...worker.modelsOnDisk];
}

/**
 * What this tAIvern's peons hold that it doesn't have, from the user's other tAIverns: for each other tAIvern and model,
 * the version a peon holds, its current one first, else its newest. A version this tAIvern has already, under any name, by
 * its plugin and files, isn't offered; one that several tAIverns have alike is offered once. `held` are the files with
 * no URL that this tAIvern's store holds. By name, then the tAIverns it comes from.
 */
export function offers(here: { models: readonly Model[]; workers: readonly WorkerStatus[] }, others: readonly OtherPool[], held: ReadonlySet<Sha256>): Offer[] {
    const offered = new Map<string, Offer>();
    for (const other of others) {
        const versionOf = (ref: ModelRef) => {
            const model = other.models.find((model) => model.name === ref.name);
            if (model?.current.version === ref.version) return model.current;
            return other.older.find((version) => same(version, ref)) ?? null;
        };
        // Each of this tAIvern's peons, by its key's id, as the other's board knows it, with what it holds there.
        const holding = here.workers.map((worker) => ({ worker, held: other.workers.filter((there) => there.id === worker.id).flatMap(heldBy) }));
        const names = new Set(holding.flatMap(({ held }) => held.map((ref) => ref.name)));
        for (const name of names) {
            const refs = holding.flatMap(({ held }) => held.filter((ref) => ref.name === name));
            const current = other.models.find((model) => model.name === name)?.current.version;
            const chosen = refs.some((ref) => ref.version === current) ? current! : Math.max(...refs.map((ref) => ref.version));
            const version = versionOf({ name, version: chosen });
            if (version === null || version.files.length === 0) continue;
            if (here.models.some((model) => sameFiles(model.current, version))) continue;
            const peons = holding.filter(({ held }) => held.some((ref) => same(ref, version))).map(({ worker }) => worker);
            const key = JSON.stringify([name, copyRequest(version)]);
            const already = offered.get(key);
            if (already !== undefined) {
                already.from.push({ pool: other.pool, version: version.version });
                for (const peon of peons) if (!already.peons.includes(peon)) already.peons.push(peon);
                continue;
            }
            const replaces = here.models.find((model) => model.name === name) ?? null;
            const missing = version.files.filter((file) => file.url === null && !held.has(file.sha256));
            offered.set(key, { version, from: [{ pool: other.pool, version: version.version }], peons, missing, replaces, rival: false });
        }
    }
    const all = [...offered.values()];
    for (const offer of all) offer.rival = all.some((other) => other !== offer && other.version.name === offer.version.name);
    return all.sort((a, b) => a.version.name.localeCompare(b.version.name) || a.from[0]!.pool.name.localeCompare(b.from[0]!.pool.name));
}

/** The files with no URL of the versions others offer, which this tAIvern's store may already hold. */
export function storedFiles(others: readonly OtherPool[]): Sha256[] {
    const versions = others.flatMap((other) => [...other.models.map((model) => model.current), ...other.older]);
    return [...new Set(versions.flatMap((version) => version.files.filter((file) => file.url === null).map((file) => file.sha256)))];
}

/** The calls reading the user's other tAIverns takes: the dashboard's, or a test's. */
export interface Reader {
    board(poolId: string): Promise<BoardView>;
    models(poolId: string): Promise<Model[]>;
    modelVersions(poolId: string, name: string): Promise<ModelVersion[]>;
    holdsFile(poolId: string, sha256: Sha256): Promise<boolean>;
}

/**
 * Reads, of each of the user's other tAIverns, the board's peons that are among `peons`, this tAIvern's, and the model
 * versions they hold there; and which of their files with no URL this tAIvern's store holds, when it has one. A tAIvern
 * where none of them holds anything costs one read, its board.
 */
export async function readOthers(reader: Reader, poolId: string, peons: readonly string[], pools: readonly Pool[], hasStore: boolean): Promise<{ others: OtherPool[]; held: Set<Sha256> }> {
    const read = await Promise.all(
        pools.filter((pool) => pool.id !== poolId).map(async (pool): Promise<OtherPool | null> => {
            const workers = (await reader.board(pool.id)).workers.filter((worker) => peons.includes(worker.id));
            const refs = workers.flatMap(heldBy);
            if (refs.length === 0) return null;
            const models = await reader.models(pool.id);
            const isCurrent = (ref: ModelRef) => models.find((model) => model.name === ref.name)?.current.version === ref.version;
            const olderNames = new Set(refs.filter((ref) => !isCurrent(ref)).map((ref) => ref.name));
            const older = (await Promise.all([...olderNames].map((name) => reader.modelVersions(pool.id, name)))).flat().filter((version) => !isCurrent(version) && refs.some((ref) => same(ref, version)));
            return { pool, workers, models, older };
        }),
    );
    const others = read.filter((other) => other !== null);
    const stored = hasStore ? storedFiles(others) : [];
    const holds = await Promise.all(stored.map(async (sha256) => ((await reader.holdsFile(poolId, sha256)) ? sha256 : null)));
    return { others, held: new Set(holds.filter((sha256) => sha256 !== null)) };
}

function same(a: ModelRef, b: ModelRef): boolean {
    return a.name === b.name && a.version === b.version;
}

/** Whether two versions are one model to a peon: the same plugin, and the same files. */
function sameFiles(a: ModelVersion, b: ModelVersion): boolean {
    const files = new Set(a.files.map((file) => file.sha256));
    return a.plugin === b.plugin && files.size === new Set(b.files.map((file) => file.sha256)).size && b.files.every((file) => files.has(file.sha256));
}
