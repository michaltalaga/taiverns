// One quest: where it is, why it waits, its progress, its todos' input and loot, and every attempt at it with its record.
// The board keeps a todo's input and output only by hash: they are shown when the tAIvern's store holds them, which is
// until a while after the quest ends (CONTEXT.md, decision 61). An ended quest is deleted here, with its input and loot
// (decision 71).

import type { Attempt, Job, JobResult, Todo } from "@taiverns/shared";
import { api } from "../api";
import { DocumentView, FileList, FileView } from "../components/files";
import { modelLabel, PeonPill, progressText } from "../components/jobs";
import { KindIcon } from "../components/kind-icon";
import { PeonLink } from "../components/peon-link";
import { Chip, Empty, ErrorNote, Fact, Facts, IdLine, Loading, PageHeader, ProgressBar, Section, Status, Time } from "../components/ui";
import { type PoolNames, useMe, usePoolNames } from "../context";
import { between, duration, when } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { questPeon } from "../peons";
import { href } from "../router";
import { jobStates, kindWords, ordinal, outcomes, requirements, waitingReason } from "../words";

export function JobPage({ poolId, jobId }: { poolId: string; jobId: string }) {
    const job = useLoad(() => api.job(poolId, jobId), [poolId, jobId], 2_000);
    const pool = useLoad(() => api.pool(poolId), [poolId]);
    const names = usePoolNames(poolId);
    const now = useNow();
    const me = useMe();
    const cancel = useAction(async () => {
        await api.cancel(poolId, jobId);
        await job.refresh();
    });
    // The way back names the tAIvern, once it is known: with two open, "Board" says neither which nor where.
    const back = { href: href({ page: "pool", poolId, tab: "board" }), label: pool.data?.name ?? "Board" };
    const remove = useAction(async () => {
        await api.deleteJob(poolId, jobId);
        window.location.hash = back.href;
    });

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
    const mayDelete = ended && (me.admin || quest.accountId === me.account.id || pool.data?.ownerAccountId === me.account.id);
    const needs = requirements(quest.requirements);
    const peon = questPeon({ worker: quest.worker, lastWorker: quest.attempts.at(-1)?.worker ?? null, endedAt: quest.endedAt });
    return (
        <main class="page">
            <PageHeader
                back={back}
                title={
                    <>
                        <KindIcon kind={quest.kind} />
                        <span class="kind">{quest.kind}</span>
                    </>
                }
                corner={peon === null ? undefined : <PeonPill poolId={poolId} peonId={peon} name={names.key(peon)} running={!ended} />}
            >
                {kindWords[quest.kind] !== undefined && <p class="lead">{kindWords[quest.kind]}</p>}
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
                    {quest.waiting.reason === "noPlugin" && (
                        <>
                            {" "}
                            A peon takes it once one that runs <code>{quest.kind}</code> joins.
                        </>
                    )}
                    {quest.waiting.until != null && <> Unless its quest giver comes back first, it is cancelled at {when(quest.waiting.until)}.</>}
                </div>
            )}

            {active && (
                <Section title="Progress">
                    <div class="card">
                        <p>
                            Peon{" "}
                            <strong>
                                <PeonLink poolId={poolId} peonId={quest.worker!}>{names.key(quest.worker!)}</PeonLink>
                            </strong>{" "}
                            is on it{quest.attempts.length > 1 && <>, the {ordinal(quest.attempts.length)} try of {quest.maxAttempts}</>}.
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
                    {quest.keptUntil !== null && <KeptUntil at={quest.keptUntil.outputs} now={now} what="loot" />}
                    <TodoResults poolId={poolId} result={quest.result} />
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
                    {quest.startedAt !== null && (
                        <Fact label="Processing">
                            <ProcessingTime quest={quest} now={now} />
                        </Fact>
                    )}
                    <Fact label="Priority">
                        {quest.priority.class}
                        {quest.priority.value !== 0 && `, ${quest.priority.value}`}
                    </Fact>
                    <Fact label="Todos">{quest.todos.length}</Fact>
                    <Fact label="Needs">{needs ?? <span class="muted">nothing in particular</span>}</Fact>
                    <Fact label="Tries">
                        {quest.attempts.length} of at most {quest.maxAttempts}
                    </Fact>
                    {quest.timeoutSeconds !== null && (
                        <Fact label="Time limit">
                            {duration(quest.timeoutSeconds * 1000)} a todo{quest.todos.length > 1 && <>, so {duration(quest.timeoutSeconds * 1000 * quest.todos.length)} a try</>}
                        </Fact>
                    )}
                    {quest.tags.length > 0 && (
                        <Fact label="Tags">
                            {quest.tags.map((tag) => (
                                <span key={tag} class="tag tag-own">
                                    {tag}
                                </span>
                            ))}
                        </Fact>
                    )}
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
                {mayDelete && (
                    <div class="toolbar">
                        <button type="button" class="button button-danger" disabled={remove.busy} onClick={() => window.confirm("Delete this quest, with its input and loot? It goes from the tAIvern for good.") && remove.run()}>
                            Delete the quest
                        </button>
                    </div>
                )}
                <ErrorNote error={cancel.error ?? remove.error} />
            </Section>

            <Section title="Input" count={quest.todos.length > 1 ? quest.todos.length : undefined}>
                {quest.keptUntil !== null && <KeptUntil at={quest.keptUntil.inputs} now={now} what="input" />}
                <TodoInputs poolId={poolId} todos={quest.todos} />
            </Section>

            <Section title="Tries" count={quest.attempts.length}>
                {quest.attempts.length === 0 && <p class="muted">No peon has taken it yet.</p>}
                <ol class="attempts">
                    {quest.attempts.map((attempt) => <AttemptItem key={attempt.number} attempt={attempt} quest={quest} names={names} now={now} />)}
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
                <span>
                    by <PeonLink poolId={quest.pool} peonId={attempt.worker}>{names.key(attempt.worker)}</PeonLink>
                </span>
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
                        <Fact label="Timings">
                            {Object.entries(record.timings).length === 0 ? <span class="muted">none</span> : (
                                Object.entries(record.timings).map(([phase, milliseconds]) => (
                                    <span key={phase} class="tag">
                                        {phase} {duration(milliseconds)}
                                    </span>
                                ))
                            )}
                        </Fact>
                    </Facts>
                    <p class="muted small">Each todo's seed and settings are in its output, with the loot.</p>
                </details>
            )}
            {record === null && attempt.outcome !== null && <Chip tone="quiet">No record</Chip>}
        </li>
    );
}

/**
 * How long the peon on the quest's latest try has worked on it, from when it took it to the quest's end, or so far; and
 * how that try's time went, by phase, once its peon has recorded it.
 */
function ProcessingTime({ quest, now }: { quest: Job; now: number }) {
    const latest = quest.attempts.at(-1);
    const phases = Object.entries(latest?.record?.timings ?? {});
    return (
        <>
            <span title="From when its peon took it: the time it waited in line left out">
                {between(quest.startedAt!, quest.endedAt, now)}
                {quest.endedAt === null && " so far"}
                {quest.attempts.length > 1 && latest !== undefined && <>, on its {ordinal(latest.number)} try</>}
            </span>
            {phases.length > 0 && (
                <span class="phases">
                    {phases.map(([phase, milliseconds]) => (
                        <span key={phase} class="tag">
                            {phase} {duration(milliseconds)}
                        </span>
                    ))}
                </span>
            )}
        </>
    );
}

/** Until when the tAIvern's store keeps an ended quest's input or loot, unless another quest or a model still needs it, or since when it may be gone. */
function KeptUntil({ at, now, what }: { at: string; now: number; what: "input" | "loot" }) {
    return (
        <p class="muted small">
            {Date.parse(at) > now ? <>The store keeps its {what} until {when(at)}, unless another quest or a model still needs it.</> : <>The store's time for its {what} ended {when(at)}: what nothing else needs is deleted.</>}
        </p>
    );
}

function TodoInputs({ poolId, todos }: { poolId: string; todos: readonly Todo[] }) {
    const many = todos.length > 1;
    return (
        <ol class={many ? "todos todos-many" : "todos"}>
            {todos.map((todo, index) => (
                <li key={index} class="todo">
                    {many && <strong>Todo {index + 1}</strong>}
                    {todo.input !== null && <DocumentView poolId={poolId} document={todo.input} label={`The input of todo ${index + 1}`} />}
                    <FileList poolId={poolId} files={todo.files} label="Input file" />
                    {todo.input === null && todo.files.length === 0 && <p class="muted small">No input.</p>}
                </li>
            ))}
        </ol>
    );
}

/**
 * Each todo's loot: its files and output document, or why it failed. The files come first, since they are what a quest
 * is posted for; beside them the document (a seed, the settings used) folds away. A todo whose loot is only its
 * document shows it open. Many todos' loot sits side by side, a picture each.
 */
function TodoResults({ poolId, result }: { poolId: string; result: JobResult }) {
    const many = result.todos.length > 1;
    return (
        <ol class={many ? "todos todos-many loot" : "todos loot"}>
            {result.todos.map((todo, index) => (
                <li key={index} class="todo">
                    {many && <strong>Todo {index + 1}</strong>}
                    {todo.error !== null && (
                        <p class="error-text">
                            {todo.error.code !== null && <code>{todo.error.code}</code>} {todo.error.message}
                        </p>
                    )}
                    <FileList poolId={poolId} files={todo.files} label="Loot file" />
                    {todo.output !== null &&
                        (todo.files.length === 0 ? <DocumentView poolId={poolId} document={todo.output} label={`The output of todo ${index + 1}`} /> : (
                            <details class="output-details">
                                <summary>Output details</summary>
                                <DocumentView poolId={poolId} document={todo.output} label={`The output of todo ${index + 1}`} />
                            </details>
                        ))}
                    {todo.error === null && todo.output === null && todo.files.length === 0 && <p class="muted small">Done, with no output.</p>}
                </li>
            ))}
        </ol>
    );
}
