// A peon, as a card: what it is doing, its machine, its models and how its quests went.

import type { WorkerStatus } from "@taiverns/shared";
import { type PoolNames, useMe } from "../context";
import { bytes, duration, share } from "../format";
import { peonControl } from "../peons";
import { href } from "../router";
import { activities, versionLabel } from "../words";
import { modelLabel, progressText } from "./jobs";
import { MemoryBar, ProgressBar, Status, Time, UsageBar } from "./ui";
import { DeletePeon } from "./delete-peon";
import { KindIcon } from "./kind-icon";
import { PeonLink } from "./peon-link";

export function WorkerCard({ worker, poolId, names, now }: { worker: WorkerStatus; poolId: string; names: PoolNames; now: number }) {
    const activity = activities[worker.activity];
    const online = worker.activity !== "offline";
    const machine = worker.machine;
    const finished = worker.stats.succeeded + worker.stats.failed + worker.stats.lost;
    return (
        <article class={`card worker ${online ? "" : "worker-offline"}`}>
            <header class="worker-header">
                <div>
                    <h3>
                        <PeonLink poolId={poolId} peonId={worker.id}>{names.key(worker.id)}</PeonLink>
                    </h3>
                    <div class="muted small">
                        {names.account(worker.accountId)}'s peon{worker.version !== null && ` · version ${worker.version}`}
                    </div>
                </div>
                <Status tone={activity.tone} label={activity.label} title={activity.meaning} pulse={worker.activity === "working"} />
            </header>

            {worker.job !== null && (
                <a class="worker-job" href={href({ page: "job", poolId, jobId: worker.job.id })}>
                    <div class="worker-job-title">
                        <KindIcon kind={worker.job.kind} />
                        <span class="kind">{worker.job.kind}</span>
                        {worker.job.model !== null && <span class="model">{modelLabel(worker.job)}</span>}
                    </div>
                    <ProgressBar step={worker.job.progress?.step ?? null} steps={worker.job.progress?.steps ?? null} label={`Progress of ${worker.job.kind}`} />
                    <div class="muted small">{progressText(worker.job)}</div>
                </a>
            )}
            {worker.activity === "idle" && worker.readySince !== null && (
                <p class="muted small">
                    Waiting for a quest since <Time instant={worker.readySince} now={now} />.
                </p>
            )}
            {worker.activity !== "idle" && worker.activity !== "working" && <p class="muted small">{activity.meaning}</p>}

            {(machine !== null || worker.cache !== null) && (
                <div class="machine">
                    {machine !== null && (
                        <>
                            {machine.gpus.map((gpu, index) => <MemoryBar key={index} label={`${gpu.name} (${gpu.backends.join(", ")})`} free={gpu.vramFreeGb} total={gpu.vramTotalGb} />)}
                            {machine.gpus.length === 0 && <p class="muted small">No GPU: it runs quests on its CPU.</p>}
                            <MemoryBar label="RAM" free={machine.ramFreeGb} total={machine.ramTotalGb} />
                        </>
                    )}
                    {worker.cache !== null && (
                        <UsageBar
                            label={`Model cache, ${worker.filesOnDisk} ${worker.filesOnDisk === 1 ? "file" : "files"}`}
                            percent={share(worker.cache.usedBytes, worker.cache.budgetBytes)}
                            text={`${bytes(worker.cache.usedBytes)} of ${bytes(worker.cache.budgetBytes)} in use`}
                            title="Model files, by hash: a file several models share is kept once. When the cache is full, the least recently used go."
                        />
                    )}
                </div>
            )}

            <dl class="worker-facts">
                <div>
                    <dt>Model loaded</dt>
                    <dd>{worker.loadedModel === null ? <span class="muted">none of this tAIvern's</span> : <span class="model">{versionLabel(worker.loadedModel)}</span>}</dd>
                </div>
                <div>
                    <dt>Models in its cache</dt>
                    <dd>
                        {worker.modelsOnDisk.length === 0 ? <span class="muted">none of this tAIvern's</span> : worker.modelsOnDisk.map((model) => <span key={versionLabel(model)} class="tag">{versionLabel(model)}</span>)}
                    </dd>
                </div>
                <div>
                    <dt>Can run</dt>
                    <dd>
                        {worker.plugins === null || worker.plugins.length === 0 ? <span class="muted">nothing declared yet</span> : (
                            worker.plugins.map((plugin) => (
                                <span key={plugin.name} class="plugin" title={`The ${plugin.name} plugin, version ${plugin.version}`}>
                                    {plugin.kinds.map((kind) => (
                                        <span key={kind} class="tag">
                                            {kind}
                                        </span>
                                    ))}
                                    <span class="muted small">
                                        via {plugin.name} {plugin.version}
                                    </span>
                                </span>
                            ))
                        )}
                    </dd>
                </div>
                <div>
                    <dt>Quests here</dt>
                    <dd>
                        {finished === 0 ? <span class="muted">none finished yet</span> : (
                            <>
                                {worker.stats.succeeded} done
                                {worker.stats.failed > 0 && `, ${worker.stats.failed} failed`}
                                {worker.stats.lost > 0 && `, ${worker.stats.lost} lost`}
                                {worker.stats.averageMs !== null && <span class="muted"> · {duration(worker.stats.averageMs)} each on average</span>}
                            </>
                        )}
                    </dd>
                </div>
                <div>
                    <dt>Last heard from</dt>
                    <dd>
                        <Time instant={worker.lastSeenAt} now={now} />
                    </dd>
                </div>
            </dl>
            <ControlPeon worker={worker} poolId={poolId} />
            {!online && <DeletePeon worker={worker} poolId={poolId} names={names} />}
        </article>
    );
}

/** The way to a peon's own page, for its user, once it answers for it. */
function ControlPeon({ worker, poolId }: { worker: WorkerStatus; poolId: string }) {
    const control = peonControl(worker, useMe().account.id);
    if (control !== "ready" && control !== "needsUpdate") return null;
    return (
        <div class="control-peon">
            <a class="button button-small" href={href({ page: "peon", poolId, peonId: worker.id })}>
                Control
            </a>
            {control === "needsUpdate" && <span class="muted small">Needs an update first.</span>}
        </div>
    );
}
