// A quest as a row of the board.

import type { JobSummary, Progress } from "@taiverns/shared";
import type { PoolNames } from "../context";
import { between } from "../format";
import { questPeon } from "../peons";
import { href } from "../router";
import { jobStates, ordinal, versionLabel, waitingReason } from "../words";
import { KindIcon } from "./kind-icon";
import { ProgressBar, Status, Time } from "./ui";

/** `tag`: the tag the list is filtered by, marked where the quest has it. */
export function JobRow({ job, poolId, names, now, tag: filtered = null }: { job: JobSummary; poolId: string; names: PoolNames; now: number; tag?: string | null }) {
    const state = jobStates[job.state];
    const active = job.state === "leased" || job.state === "running";
    const progress = job.progress;
    const peon = questPeon(job);
    return (
        <a class="row job-row" href={href({ page: "job", poolId, jobId: job.id })}>
            <div class="row-main">
                <div class="row-title">
                    {job.waiting !== null && <span class="place" title={`${ordinal(job.waiting.position)} in line`}>#{job.waiting.position}</span>}
                    <KindIcon kind={job.kind} />
                    <span class="kind">{job.kind}</span>
                    {job.model !== null && <span class="model">{modelLabel(job)}</span>}
                    {job.priority.class === "interactive" && <span class="tag">interactive</span>}
                    {job.priority.value !== 0 && <span class="tag">priority {job.priority.value}</span>}
                    {job.tags.map((tag) => (
                        <span key={tag} class={tag === filtered ? "tag tag-own tag-match" : "tag tag-own"} title="A tag its quest giver gave it">
                            {tag}
                        </span>
                    ))}
                </div>
                <div class="row-meta">
                    <span>from {names.key(job.keyId)}</span>
                    {job.todoCount > 1 && <span>· {job.todoCount} todos</span>}
                    {job.attemptCount > 1 && <span>· try {job.attemptCount} of {job.maxAttempts}</span>}
                </div>
                {job.waiting !== null && <div class={`row-note ${job.waiting.reason === "busy" ? "" : "row-note-warning"}`}>{waitingReason(job.waiting.reason, job.kind, job.requirements, modelLabel(job))}</div>}
                {active && (
                    <div class="row-progress">
                        <ProgressBar step={progress?.step ?? null} steps={progress?.steps ?? null} label={`Progress of ${job.kind}`} />
                        <span class="muted">{progressText(job)}</span>
                    </div>
                )}
                {job.state === "failed" && job.error !== null && <div class="row-note row-note-bad">{job.error.message}</div>}
            </div>
            <div class="row-side">
                {peon !== null && <RowPeon name={names.key(peon)} running={job.endedAt === null} />}
                <span class="row-when">
                    <Status tone={state.tone} label={state.label} title={state.meaning} pulse={active} />
                    <span class="muted small">
                        {job.endedAt !== null
                            ? (
                                <>
                                    {job.state === "succeeded" ? "took" : "ended after"} {between(job.createdAt, job.endedAt, now)}, <Time instant={job.endedAt} now={now} />
                                </>
                            )
                            : (
                                <>
                                    posted <Time instant={job.createdAt} now={now} />
                                </>
                            )}
                    </span>
                </span>
            </div>
        </a>
    );
}

/** The peon a quest's row names, in its top right corner, where it is found at a glance down a list. */
function RowPeon({ name, running }: { name: string; running: boolean }) {
    return (
        <span class="row-peon" title={running ? `The peon on it: ${name}` : `The peon that ran it: ${name}`}>
            <span class="row-peon-label">peon</span>
            <span class="row-peon-name">{name}</span>
        </span>
    );
}

/** "load · 12 of 30 · loading the model", or what the state says while there is no progress yet. */
export function progressText(job: Pick<JobSummary, "state"> & { progress: Progress | null }): string {
    const progress = job.progress;
    const steps = progress?.step != null && progress.steps != null ? `${progress.step} of ${progress.steps}` : null;
    const todo = progress?.todo != null && progress.todos != null && progress.todos > 1 ? `todo ${progress.todo} of ${progress.todos}` : null;
    const parts = [todo, progress?.stage, steps, progress?.message].filter((part): part is string => part != null && part !== "");
    if (parts.length > 0) return parts.join(" · ");
    return job.state === "leased" ? "getting ready" : "working";
}

/** The model a quest runs with, and its version: "my-image-model v2". */
export function modelLabel(job: { model: string | null; modelVersion: number | null }): string | null {
    if (job.model === null) return null;
    return job.modelVersion === null ? job.model : versionLabel({ name: job.model, version: job.modelVersion });
}
