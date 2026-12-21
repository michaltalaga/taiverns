// A quest as a row of the board: its kind's icon at the left, two lines tall; what it is and who posted it, then its tags
// and counts; and in its top right corner the peon on it or that ran it, with its state and how long the peon has worked
// on it under that, and under those when it was posted and when it ended.

import type { JobSummary, Progress } from "@taiverns/shared";
import type { PoolNames } from "../context";
import { between } from "../format";
import { questPeon } from "../peons";
import { href } from "../router";
import { jobStates, ordinal, versionLabel, waitingReason } from "../words";
import { KindIcon } from "./kind-icon";
import { NestedPeonLink } from "./peon-link";
import { ClockTime, ProgressBar, Status } from "./ui";

/** `tag`: the tag the list is filtered by, marked where the quest has it. */
export function JobRow({ job, poolId, names, now, tag: filtered = null }: { job: JobSummary; poolId: string; names: PoolNames; now: number; tag?: string | null }) {
    const state = jobStates[job.state];
    const active = job.state === "leased" || job.state === "running";
    const progress = job.progress;
    const peon = questPeon(job);
    const counts = [job.todoCount > 1 && `${job.todoCount} todos`, job.attemptCount > 1 && `try ${job.attemptCount} of ${job.maxAttempts}`].filter(Boolean).join(" · ");
    const tagged = job.priority.class === "interactive" || job.priority.value !== 0 || job.tags.length > 0;
    return (
        <a class="row job-row" href={href({ page: "job", poolId, jobId: job.id })}>
            <KindIcon kind={job.kind} />
            <div class="row-main">
                <div class="row-title">
                    {job.waiting !== null && <span class="place" title={`${ordinal(job.waiting.position)} in line`}>#{job.waiting.position}</span>}
                    <span class="kind">{job.kind}</span>
                    {job.model !== null && <span class="model">{modelLabel(job)}</span>}
                    <Pill name={names.key(job.keyId)} title="The quest giver that posted it" tone="giver" />
                </div>
                {(tagged || counts !== "") && (
                    <div class="row-meta">
                        {job.priority.class === "interactive" && <span class="tag">interactive</span>}
                        {job.priority.value !== 0 && <span class="tag">priority {job.priority.value}</span>}
                        {job.tags.map((tag) => (
                            <span key={tag} class={tag === filtered ? "tag tag-own tag-match" : "tag tag-own"} title="A tag its quest giver gave it">
                                {tag}
                            </span>
                        ))}
                        {counts !== "" && <span>{counts}</span>}
                    </div>
                )}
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
                {peon !== null && <PeonPill poolId={poolId} peonId={peon} name={names.key(peon)} running={job.endedAt === null} />}
                <span class="row-when">
                    <Status tone={state.tone} label={state.label} title={state.meaning} pulse={active} />
                    {job.startedAt !== null && <Processing startedAt={job.startedAt} endedAt={job.endedAt} now={now} />}
                </span>
                <span class="row-times muted small">
                    <span>
                        posted <ClockTime instant={job.createdAt} sameDayAs={now} />
                    </span>
                    {job.endedAt !== null && (
                        <span>
                            ended <ClockTime instant={job.endedAt} sameDayAs={Date.parse(job.createdAt)} />
                        </span>
                    )}
                </span>
            </div>
        </a>
    );
}

/** How long the peon on a quest's latest try has worked on it, from when it took the quest: not the time it waited in line. */
function Processing({ startedAt, endedAt, now }: { startedAt: string; endedAt: string | null; now: number }) {
    return (
        <span class="processing muted small" title="How long its peon worked on it, from when it took it: the time it waited in line left out">
            processing {between(startedAt, endedAt, now)}
            {endedAt === null && " so far"}
        </span>
    );
}

/**
 * The peon on a quest, or that ran it, by name alone: in a quest's row, its top right corner, where it is found at a glance
 * down a list; a click opens the peon's stats.
 */
export function PeonPill({ poolId, peonId, name, running }: { poolId: string; peonId: string; name: string; running: boolean }) {
    return (
        <NestedPeonLink poolId={poolId} peonId={peonId} class="pill pill-peon" title={`${running ? "The peon on it" : "The peon that ran it"}: ${name}. Click for its stats.`}>
            <span class="pill-name">{name}</span>
        </NestedPeonLink>
    );
}

/** A name in a pill, which its place and colour say the role of: a quest's peon, or its quest giver. */
function Pill({ name, title, tone }: { name: string; title: string; tone: "peon" | "giver" }) {
    return (
        <span class={`pill pill-${tone}`} title={title}>
            <span class="pill-name">{name}</span>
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
