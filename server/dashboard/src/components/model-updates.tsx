// On the Models tab, for a tAIvern's owner: whether a model could be better than it is, as its repositories on the hub
// are now (src/model-updates.ts), and what each peon still has to fetch once it has changed.

import type { ModelVersion, WorkerStatus } from "@taiverns/shared";
import { Fragment } from "preact";
import { type PoolNames, useMe } from "../context";
import { bytes, day } from "../format";
import { type BetterFile, precisionOf, precisionWords, type UpdateState } from "../model-updates";
import { holders } from "../model-versions";
import { peonControl } from "../peons";
import { href } from "../router";

const described = (path: string, size: number) => {
    const precision = precisionOf(path);
    return `${bytes(size)}${precision === null ? "" : `, ${precisionWords(precision)}`}`;
};

/** The better files found for a model, each with the one it has; `vramGb` is the most GPU memory a peon has. */
export function BetterFiles({ files, vramGb }: { files: BetterFile[]; vramGb: number | null }) {
    return (
        <div class="callout callout-good better-files">
            <p>
                <strong>A better file is out.</strong> Press Update to see what would change: nothing does until you confirm it.
            </p>
            <ul>
                {files.map(({ current, place, file, model, why }) => (
                    <li key={file.path}>
                        {why === "bigger"
                            ? (
                                <>
                                    <strong>{file.path}</strong> ({described(file.path, file.size)}) in place of {place.path} ({described(place.path, current.size)}).{vramGb !== null && ` It should fit a ${Math.round(vramGb)} GB GPU.`}
                                </>
                            )
                            : (
                                <>
                                    <strong>{file.path}</strong> has changed in {model.repo} since{model.updatedAt !== null && `, which was last updated on ${day(model.updatedAt)}`}.
                                </>
                            )}
                    </li>
                ))}
            </ul>
        </div>
    );
}

/** What is known of a model's updates while there is none to show. */
export function UpdateNote({ state, vramGb }: { state: UpdateState; vramGb: number | null }) {
    switch (state.state) {
        case "checking":
            return <span class="muted">asking Hugging Face…</span>;
        case "unknown":
            return <span class="muted">can't be looked up: its files aren't from Hugging Face</span>;
        case "failed":
            return <span class="muted">couldn't be looked up: {state.error.message}</span>;
        case "better":
            return <>available, as above</>;
        case "best":
            return <span class="muted">none: its files are the newest in their repositories{vramGb === null ? "; whether bigger ones fit isn't known until a peon says what GPU it has" : `, and the biggest that should fit a ${Math.round(vramGb)} GB GPU`}</span>;
    }
}

/** What is left to do once a model is added or updated: each peon that runs its plugin and hasn't all its files fetches them, `size` bytes, on its own page. */
export function FetchNext({ poolId, version, size, workers, names }: { poolId: string; version: ModelVersion; size: number; workers: WorkerStatus[]; names: PoolNames }) {
    const me = useMe();
    const held = holders(workers, version);
    const left = workers.filter((worker) => worker.plugins?.some((plugin) => plugin.name === version.plugin) && !held.loaded.includes(worker) && !held.onDisk.includes(worker));
    if (left.length === 0 || size === 0) return null;
    return (
        <p>
            <strong>Next:</strong> fetch its files, {bytes(size)}, with Fetch it on the Setup tab of {left.map((worker, index) => (
                <Fragment key={worker.id}>
                    {index > 0 && (index === left.length - 1 ? " and " : ", ")}
                    {peonControl(worker, me.account.id) === "ready" ? <a href={href({ page: "peon", poolId, peonId: worker.id })}>{names.key(worker.id)}</a> : names.key(worker.id)}
                </Fragment>
            ))}. A peon takes its quests once it has them.
        </p>
    );
}
