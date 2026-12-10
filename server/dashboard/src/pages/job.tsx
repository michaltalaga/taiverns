// One quest: where it is, why it waits, its progress, its input and loot, and every attempt at it with its record.

import type { Attempt, Job } from "@taiverns/shared";
import { api } from "../api";
import { FileList, FileView } from "../components/files";
import { modelLabel, progressText } from "../components/jobs";
import { Chip, Empty, ErrorNote, Fact, Facts, IdLine, JsonView, Loading, PageHeader, ProgressBar, Section, Status, Time } from "../components/ui";
import { type PoolNames, useMe, usePoolNames } from "../context";
import { between, duration, when } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { href } from "../router";
import { jobStates, ordinal, outcomes, requirements, waitingReason } from "../words";

export function JobPage({ poolId, jobId }: { poolId: string; jobId: string }) {
    const job = useLoad(() => api.job(poolId, jobId), [poolId, jobId], 2_000);
    const names = usePoolNames(poolId);
    const now = useNow();
    const me = useMe();
    const cancel = useAction(async () => {
        await api.cancel(poolId, jobId);
        await job.refresh();
    });
    const back = { href: href({ page: "pool", poolId, tab: "board" }), label: "Board" };

    if (job.data === null) {
        return (
            <main class="page">
                <PageHeader back={back} title="Quest" />
                {job.error === null ? <Loading /> : <Empty title="This quest can't be shown.">{job.error.message}</Empty>}
            </main>
        );
    }
    const quest = job.data;
    const state = jobStates[quest.state];
    const ended = quest.endedAt !== null;
    const active = quest.state === "leased" || quest.state === "running";
    const mayCancel = !ended && (me.admin || quest.accountId === me.account.id);
    const needs = requirements(quest.requirements);
    return (
        <main class="page">
            <PageHeader back={back} title={<span class="kind">{quest.kind}</span>}>
                <div class="chips">
                    <Status tone={state.tone} label={state.label} title={state.meaning} pulse={active} />
                    {quest.model !== null && <span class="model">{modelLabel(quest)}</span>}
                    {quest.priority.class === "interactive" && <span class="tag">interactive</span>}
                </div>
                <p class="muted">{state.meaning}</p>
            </PageHeader>
            <ErrorNote error={job.error}>Can't refresh: {job.error?.message}</ErrorNote>

            {quest.waiting !== null && (
                <div class={`callout ${quest.waiting.reason === "busy" ? "callout-waiting" : "callout-warning"}`}>
                    <strong>{ordinal(quest.waiting.position)} in line.</strong> {waitingReason(quest.waiting.reason, quest.kind, quest.requirements, modelLabel(quest))}
                    {quest.waiting.reason === "noPlugin" && <> A peon takes it once one that runs <code>{quest.kind}</code> joins.</>}
                    {quest.waiting.until != null && <> Unless its quest giver comes back first, it is cancelled at {when(quest.waiting.until)}.</>}
                </div>
            )}

            {active && (
                <Section title="Progress">
                    <div class="card">
                        <p>
                            Peon <strong>{names.key(quest.worker!)}</strong> is on it{quest.attempts.length > 1 && <>, the {ordinal(quest.attempts.length)} try of {quest.maxAttempts}</>}.
                        </p>
                        <ProgressBar step={quest.progress?.step ?? null} steps={quest.progress?.steps ?? null} label="Progress" />
                        <p class="muted small">{progressText(quest)}</p>
                        {quest.progress?.preview != null && <FileView poolId={poolId} sha256={quest.progress.preview} label="Preview" />}
                    </div>
                </Section>
            )}

            {quest.state === "failed" && quest.error !== null && (
                <div class="callout callout-bad">
                    <strong>Failed{quest.error.code !== null && <> ({quest.error.code})</>}:</strong> {quest.error.message}
                </div>
            )}
            {quest.state === "cancelled" && quest.error !== null && (
                <div class="callout callout-warning">
                    <strong>Cancelled by the server{quest.error.code !== null && <> ({quest.error.code})</>}:</strong> {quest.error.message}
                </div>
            )}

            {quest.result !== null && (
                <Section title="Loot">
                    <FileList poolId={poolId} files={quest.result.files} label="Loot file" />
                    {quest.result.output !== null && <JsonView value={quest.result.output} label="The loot's output" />}
                    {quest.result.output === null && quest.result.files.length === 0 && <p class="muted">The quest succeeded with no output.</p>}
                </Section>
            )}

            <Section title="The quest">
                <Facts>
                    <Fact label="Posted by">
                        {names.key(quest.keyId)} <span class="muted">({names.account(quest.accountId)})</span>
                    </Fact>
                    <Fact label="Posted">
                        <Time instant={quest.createdAt} now={now} /> <span class="muted">· {when(quest.createdAt)}</span>
                    </Fact>
                    {ended && <Fact label="Ended">{when(quest.endedAt!)}, {between(quest.createdAt, quest.endedAt, now)} after it was posted</Fact>}
                    <Fact label="Priority">
                        {quest.priority.class}
                        {quest.priority.value !== 0 && `, ${quest.priority.value}`}
                    </Fact>
                    <Fact label="Needs">{needs ?? <span class="muted">nothing in particular</span>}</Fact>
                    <Fact label="Tries">
                        {quest.attempts.length} of at most {quest.maxAttempts}
                    </Fact>
                    {quest.timeoutSeconds !== null && <Fact label="Time limit">{duration(quest.timeoutSeconds * 1000)} a try</Fact>}
                    {quest.idempotencyKey !== null && (
                        <Fact label="Idempotency key">
                            <code>{quest.idempotencyKey}</code>
                        </Fact>
                    )}
                </Facts>
                {mayCancel && (
                    <div class="toolbar">
                        <button type="button" class="button button-danger" disabled={cancel.busy} onClick={() => window.confirm("Cancel this quest? A peon working on it stops.") && cancel.run()}>
                            Cancel the quest
                        </button>
                    </div>
                )}
                <ErrorNote error={cancel.error} />
            </Section>

            <Section title="Input">
                <FileList poolId={poolId} files={quest.files} label="Input file" />
                <JsonView value={quest.input} label="The quest's input" />
            </Section>

            <Section title="Tries" count={quest.attempts.length}>
                {quest.attempts.length === 0 && <p class="muted">No peon has taken it yet.</p>}
                <ol class="attempts">
                    {quest.attempts.map((attempt) => (
                        <AttemptItem key={attempt.number} attempt={attempt} quest={quest} names={names} now={now} />
                    ))}
                </ol>
            </Section>

            <Section title="Ids">
                <IdLine label="Quest" id={quest.id} />
            </Section>
        </main>
    );
}

function AttemptItem({ attempt, quest, names, now }: { attempt: Attempt; quest: Job; names: PoolNames; now: number }) {
    const outcome = attempt.outcome === null ? null : outcomes[attempt.outcome];
    const record = attempt.record;
    return (
        <li class="card attempt">
            <header>
                <strong>Try {attempt.number}</strong>
                <span>by {names.key(attempt.worker)}</span>
                {outcome === null ? <Status tone="active" label="Under way" pulse /> : <Status tone={outcome.tone} label={outcome.label} />}
            </header>
            <p class="muted small">
                Taken <Time instant={attempt.leasedAt} now={now} />, {attempt.endedAt === null ? <>{between(attempt.leasedAt, null, now)} so far</> : <>took {between(attempt.leasedAt, attempt.endedAt, now)}</>}
            </p>
            {attempt.error !== null && (
                <p class="error-text">
                    {attempt.error.code !== null && <code>{attempt.error.code}</code>} {attempt.error.message}
                    {attempt.error.retryable && attempt.number < quest.maxAttempts && <span class="muted"> · worth another try</span>}
                </p>
            )}
            {record !== null && (
                <details class="record">
                    <summary>The record: how to run it again</summary>
                    <Facts>
                        <Fact label="Plugin">
                            {record.plugin}
                            {record.pluginVersion !== null && ` ${record.pluginVersion}`} <span class="muted">· peon version {record.workerVersion}</span>
                        </Fact>
                        <Fact label="Model">{record.model === null ? <span class="muted">none</span> : <>{record.model.id}</>}</Fact>
                        {record.model !== null && record.model.files.length > 0 && (
                            <Fact label="Model files">
                                {record.model.files.map((sha256) => (
                                    <code key={sha256} class="hash" title={sha256}>
                                        {sha256}
                                    </code>
                                ))}
                            </Fact>
                        )}
                        <Fact label="Seed">{record.seed ?? <span class="muted">none</span>}</Fact>
                        <Fact label="Timings">
                            {Object.entries(record.timings).length === 0 ? (
                                <span class="muted">none</span>
                            ) : (
                                Object.entries(record.timings).map(([phase, milliseconds]) => (
                                    <span key={phase} class="tag">
                                        {phase} {duration(milliseconds)}
                                    </span>
                                ))
                            )}
                        </Fact>
                    </Facts>
                    <JsonView value={record.parameters} label="The parameters used" />
                </details>
            )}
            {record === null && attempt.outcome !== null && <Chip tone="quiet">No record</Chip>}
        </li>
    );
}
