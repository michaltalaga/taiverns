// A tAIvern: its board (what waits, what runs, what just ended), its peons, its history, its members and, for its
// owner, where its files are stored, a key for each new quest giver, and invitations for peons.

import { type BoardView, type CreatedKey, type JobPage, type JobState, type Key, maxTagLength, type Pool, type WorkerStatus } from "@taiverns/shared";
import type { ComponentChildren } from "preact";
import { useEffect, useState } from "preact/hooks";
import { api } from "../api";
import { JobRow } from "../components/jobs";
import { Chip, Copy, Day, Empty, ErrorNote, Loading, NotFound, PageHeader, Section, Tile } from "../components/ui";
import { WorkerCard } from "../components/workers";
import { CreatedNotice, NewKey } from "./keys";
import { ModelsTab } from "./models";
import { InvitePeon } from "./peons";
import { SettingsTab } from "./settings";
import { StorageTab } from "./storage";
import { type PoolNames, useMe, usePoolNames } from "../context";
import { ago } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { pairCommand } from "../peon-links";
import { byPower, historyPeons, joinedPeons, peonCounts } from "../peons";
import { href, type PoolTab } from "../router";

const tabs: { tab: PoolTab; label: string; ownerOnly?: boolean }[] = [
    { tab: "board", label: "Board" },
    { tab: "workers", label: "Peons" },
    { tab: "models", label: "Models" },
    { tab: "jobs", label: "History" },
    { tab: "members", label: "Members" },
    { tab: "storage", label: "Storage", ownerOnly: true },
    { tab: "settings", label: "Settings", ownerOnly: true },
];

export function PoolPage({ poolId, tab }: { poolId: string; tab: PoolTab }) {
    const me = useMe();
    const pool = useLoad(() => api.pool(poolId), [poolId], 60_000);
    const board = useLoad(() => api.board(poolId), [poolId], 3_000);
    const names = usePoolNames(poolId);
    const now = useNow();
    // A new key's secret, shown until its owner says they have copied it, or leaves for another tAIvern.
    const [created, setCreated] = useState<CreatedKey | null>(null);
    useEffect(() => setCreated(null), [poolId]);

    if (pool.data === null) {
        return <main class="page">{pool.error === null ? <Loading /> : <Empty title="This tAIvern can't be shown.">{pool.error.message}</Empty>}</main>;
    }
    const owns = me.admin || pool.data.ownerAccountId === me.account.id;
    // A tab that isn't listed for this key is no page at all to it, like an admin's page to a user.
    const listed = tabs.filter((entry) => owns || entry.ownerOnly !== true);
    if (!listed.some((entry) => entry.tab === tab)) return <NotFound />;
    // Its owner makes quest givers' keys here, in their own account. An admin's key belongs to no account to make them in.
    const newQuestGiver = me.role === "account" && me.account.id === pool.data.ownerAccountId
        ? (
            <NewKey
                accountId={me.account.id}
                kinds={["client"]}
                pool={pool.data}
                onCreated={async (key) => {
                    setCreated(key);
                    await names.refresh();
                }}
            />
        )
        : null;
    const view = board.data;
    return (
        <main class="page">
            <PageHeader back={{ href: "#/", label: "tAIverns" }} title={pool.data.name}>
                <div class="chips">
                    <Chip tone="quiet">{pool.data.public ? "Public" : "Private"}</Chip>
                    <Live at={board.at} error={board.error} now={now} />
                </div>
            </PageHeader>
            <nav class="tabs" aria-label="This tAIvern">
                {listed.map((entry) => (
                    <a key={entry.tab} href={href({ page: "pool", poolId, tab: entry.tab })} class={entry.tab === tab ? "tab tab-current" : "tab"} aria-current={entry.tab === tab ? "page" : undefined}>
                        {entry.label}
                        {entry.tab === "workers" && view !== null && <span class="count">{view.workers.filter((worker) => worker.activity !== "offline").length}</span>}
                        {entry.tab === "board" && view !== null && view.counts.queued + view.counts.leased + view.counts.running > 0 && <span class="count">{view.counts.queued + view.counts.leased + view.counts.running}</span>}
                    </a>
                ))}
            </nav>
            {created !== null && <CreatedNotice created={created} poolName={pool.data.name} onDone={() => setCreated(null)} />}
            {view === null && tab !== "jobs" && tab !== "members" && tab !== "models" && tab !== "storage" && tab !== "settings"
                ? (
                    board.error === null ? <Loading /> : <ErrorNote error={board.error} />
                )
                : (
                    <>
                        {tab === "board" && view !== null && <BoardTab poolId={poolId} view={view} names={names} now={now} newQuestGiver={newQuestGiver} />}
                        {tab === "workers" && view !== null && <WorkersTab pool={pool.data} owns={owns} view={view} names={names} now={now} />}
                        {tab === "models" && <ModelsTab poolId={poolId} owns={owns} workers={view?.workers ?? null} names={names} now={now} />}
                        {tab === "jobs" && <HistoryTab poolId={poolId} names={names} workers={view?.workers ?? []} now={now} />}
                        {tab === "members" && <MembersTab pool={pool.data} names={names} now={now} newQuestGiver={newQuestGiver} />}
                        {tab === "storage" && <StorageTab pool={pool.data} />}
                        {tab === "settings" && <SettingsTab pool={pool.data} />}
                    </>
                )}
        </main>
    );
}

/** Whether the board is up to date: a dot that says when it last came, or that the server can't be reached. */
function Live({ at, error, now }: { at: number | null; error: Error | null; now: number }) {
    if (error !== null) return <Chip tone="bad" title={error.message}>Can't reach the server</Chip>;
    if (at === null) return null;
    const seconds = Math.max(0, Math.round((now - at) / 1000));
    return (
        <span class="live" title="The board refreshes every few seconds.">
            <span class="dot pulse" aria-hidden="true" />
            Live{seconds >= 10 && ` · ${ago(new Date(at).toISOString(), now)}`}
        </span>
    );
}

function BoardTab({ poolId, view, names, now, newQuestGiver }: { poolId: string; view: BoardView; names: PoolNames; now: number; newQuestGiver: ComponentChildren }) {
    const online = view.workers.filter((worker) => worker.activity !== "offline");
    const idle = online.filter((worker) => worker.activity === "idle").length;
    const working = online.filter((worker) => worker.activity === "working").length;
    const peons = peonCounts(names.keys, view.workers, poolId);
    const inProgress = view.counts.leased + view.counts.running;
    const open = inProgress + view.counts.queued;
    const total = Object.values(view.counts).reduce((sum, count) => sum + count, 0);
    const workersTab = href({ page: "pool", poolId, tab: "workers" });
    // A tAIvern with nothing yet, no quest and no peon, shows how to start rather than a row of zeros.
    const started = total > 0 || view.workers.length > 0;
    return (
        <>
            {started && (
                <div class="tiles">
                    <Tile label="Waiting" value={view.counts.queued} tone={view.counts.queued > 0 ? "waiting" : undefined} hint={view.queued[0] !== undefined ? <>oldest posted {ago(oldest(view), now)}</> : "nothing on the board"} />
                    <Tile label="In progress" value={inProgress} tone={inProgress > 0 ? "active" : undefined} hint={inProgress === 1 ? "1 quest" : `${inProgress} quests`} />
                    <Tile label="Peons online" value={`${peons.online} of ${peons.joined}`} href={workersTab} hint={online.length === 0 ? "none connected" : [working > 0 && `${working} on a quest`, idle > 0 && `${idle} idle`].filter(Boolean).join(", ") || "busy elsewhere"} />
                    <Tile label="Done in 24 h" value={view.lastDay.succeeded} tone={view.lastDay.succeeded > 0 ? "good" : undefined} hint={`${view.counts.succeeded} in all`} />
                    <Tile label="Failed in 24 h" value={view.lastDay.failed} tone={view.lastDay.failed > 0 ? "bad" : undefined} hint={view.lastDay.cancelled > 0 ? `${view.lastDay.cancelled} cancelled` : `${view.counts.failed} in all`} />
                </div>
            )}

            {total === 0 && (
                <Empty title="No quests yet.">
                    <p>
                        Quests come from quest givers: apps, projects and agents such as Claude Code, which post AI work to this tAIvern with a <strong>quest giver key</strong>. {newQuestGiver === null
                            ? (
                                <>
                                    Make one on <a href={href({ page: "keys" })}>your keys</a>: it comes with how a project or an agent posts with it.
                                </>
                            )
                            : (
                                "Make one here: it comes with how a project or an agent posts with it."
                            )}
                    </p>
                    {newQuestGiver}
                    {view.workers.length === 0 && (
                        <p>
                            Then start a peon, on any machine with a GPU, to take them: see <a href={workersTab}>Peons</a>.
                        </p>
                    )}
                </Empty>
            )}

            {/* What is open matters most, so it always has its place first, each quest in full, even when there is none. */}
            {total > 0 && (
                <Section title="Open quests" count={open}>
                    {open === 0 ? <p class="muted small section-note">Nothing is waiting or in progress. A quest shows here, with its progress, from the moment it is posted until it ends.</p> : (
                        view.counts.queued > 0 && <p class="muted small section-note">In progress first, then those waiting, in line: interactive quests first, then by priority, then the oldest. A peon that has a quest's model loaded may take it out of turn.</p>
                    )}
                    {open > 0 && (
                        <div class="list">
                            {[...view.active, ...view.queued].map((job) => <JobRow key={job.id} job={job} poolId={poolId} names={names} now={now} />)}
                        </div>
                    )}
                    {view.counts.queued > view.queued.length && (
                        <p class="more">
                            and {view.counts.queued - view.queued.length} more waiting · <a href={href({ page: "pool", poolId, tab: "jobs" })}>see them all</a>
                        </p>
                    )}
                </Section>
            )}

            {view.recent.length > 0 && (
                <Section title="Last finished" actions={<a href={href({ page: "pool", poolId, tab: "jobs" })}>All quests in History ›</a>}>
                    <div class="list">
                        {view.recent.map((job) => <JobRow key={job.id} job={job} poolId={poolId} names={names} now={now} />)}
                    </div>
                </Section>
            )}
        </>
    );
}

/** When the quest that has waited longest of those shown was posted. */
function oldest(view: BoardView): string {
    return view.queued.reduce((earliest, job) => (job.createdAt < earliest ? job.createdAt : earliest), view.queued[0]!.createdAt);
}

function WorkersTab({ pool, owns, view, names, now }: { pool: Pool; owns: boolean; view: BoardView; names: PoolNames; now: number }) {
    const poolId = pool.id;
    const seen = new Set(view.workers.map((worker) => worker.id));
    const joined = joinedPeons(names.keys, poolId);
    return (
        <>
            <p class="lead small">Peons are the programs that run quests, on machines with a GPU. Each runs one quest at a time, and takes the quest whose model it already has, when it can.</p>
            {view.workers.length === 0 && joined.length === 0 && (
                <Empty title="No peon has joined this tAIvern yet.">
                    {owns
                        ? (
                            <p>
                                A peon is the program that runs quests, on a machine with a GPU. Invite one below: with a join link for your own machine, or by pairing any machine.
                            </p>
                        )
                        : (
                            <>
                                <p>
                                    A peon is the program that runs quests, on a machine with a GPU. Run this on the machine, then enter the code it shows on <a href={href({ page: "pair" })}>Pair a peon</a>, and pick this tAIvern:
                                </p>
                                <pre class="command">{pairCommand(window.location.origin)}</pre>
                            </>
                        )}
                </Empty>
            )}
            <div class="worker-grid">
                {byPower(view.workers, (id) => names.key(id)).map((worker) => <WorkerCard key={worker.id} worker={worker} poolId={poolId} names={names} now={now} />)}
            </div>
            <PoolPeons pool={pool} owns={owns} joined={joined} seen={seen} names={names} now={now} />
            {owns && <InvitePeon pool={pool} names={names} now={now} />}
        </>
    );
}

/**
 * The peons that serve the tAIvern, whose keys have joined it, each removed by its own user or the tAIvern's owner; and
 * the user's own peons that don't serve it yet, to add. A peon follows at once, with no new command (CONTEXT.md, decision 60).
 */
function PoolPeons({ pool, owns, joined, seen, names, now }: { pool: Pool; owns: boolean; joined: Key[]; seen: Set<string>; names: PoolNames; now: number }) {
    const me = useMe();
    const yours = me.role === "account" ? names.keys.filter((key) => key.role === "worker" && key.revokedAt === null && key.accountId === me.account.id && !(key.pools ?? []).includes(pool.id)) : [];
    const [adding, setAdding] = useState("");
    const add = useAction(async (keyId: string) => {
        await api.addPeon(pool.id, keyId);
        setAdding("");
        await names.refresh();
    });
    const remove = useAction(async (key: Key) => {
        await api.removePeon(pool.id, key.id);
        await names.refresh();
    });
    if (joined.length === 0 && yours.length === 0) return null;
    return (
        <Section title="Peons of this tAIvern" count={joined.length}>
            <p class="muted small section-note">A peon serves each tAIvern it is added to, and starts or stops taking a tAIvern's quests within seconds of being added or removed, with no new command.</p>
            {joined.length > 0 && (
                <div class="list">
                    {joined.map((key) => (
                        <div key={key.id} class="row">
                            <div class="row-main">
                                <div class="row-title">
                                    {key.name}
                                    {seen.has(key.id) ? <Chip tone="good">Connected</Chip> : <Chip tone="quiet">Not connected</Chip>}
                                </div>
                                <div class="row-meta">
                                    {names.account(key.accountId)}'s · made {ago(key.createdAt, now)}
                                </div>
                            </div>
                            {(owns || key.accountId === me.account.id) && (
                                <button type="button" class="button button-small button-danger" disabled={remove.busy} onClick={() => window.confirm(`Remove ${key.name} from ${pool.name}? It stops taking its quests at once, and a quest it is on goes back to the board.`) && remove.run(key)}>
                                    Remove
                                </button>
                            )}
                        </div>
                    ))}
                </div>
            )}
            <ErrorNote error={remove.error} />
            {yours.length > 0 && (
                <form
                    class="toolbar"
                    onSubmit={(event) => {
                        event.preventDefault();
                        if (adding !== "") void add.run(adding);
                    }}
                >
                    <label for="add-peon">Add a peon of yours</label>
                    <select id="add-peon" value={adding} onChange={(event) => setAdding((event.target as HTMLSelectElement).value)}>
                        <option value="">Choose a peon</option>
                        {yours.map((key) => (
                            <option key={key.id} value={key.id}>
                                {key.name}
                            </option>
                        ))}
                    </select>
                    <button type="submit" class="button button-small" disabled={add.busy || adding === ""}>
                        Add
                    </button>
                </form>
            )}
            <ErrorNote error={add.error} />
        </Section>
    );
}

const filters: { label: string; states: JobState[] }[] = [
    { label: "All", states: [] },
    { label: "Waiting", states: ["queued"] },
    { label: "In progress", states: ["leased", "running"] },
    { label: "Done", states: ["succeeded"] },
    { label: "Failed", states: ["failed"] },
    { label: "Cancelled", states: ["cancelled"] },
];

function HistoryTab({ poolId, names, workers, now }: { poolId: string; names: PoolNames; workers: readonly WorkerStatus[]; now: number }) {
    const [filter, setFilter] = useState(0);
    // The tag typed, and the one the list shows the quests of, once Enter or Show is pressed: none while it is empty.
    const [typed, setTyped] = useState("");
    const [tag, setTag] = useState("");
    // The peon the list shows the quests of, by its key's id: any while it is empty.
    const [peon, setPeon] = useState("");
    const [before, setBefore] = useState<string[]>([]);
    const jobFilter = { states: filters[filter]!.states, tags: tag === "" ? [] : [tag], worker: peon === "" ? null : peon };
    const pages = useLoad(
        async () => {
            const loaded = [await api.jobs(poolId, jobFilter, null)];
            for (const cursor of before) loaded.push(await api.jobs(poolId, jobFilter, cursor));
            return loaded;
        },
        [poolId, filter, tag, peon, before.length],
        before.length === 0 ? 5_000 : null,
    );
    const showTag = (value: string) => {
        setTag(value);
        setBefore([]);
    };
    const peons = historyPeons(names.keys, workers, poolId, (id) => names.key(id));
    // What was shown stays while older pages load, so that the list doesn't blank out and lose its place.
    const [shown, setShown] = useState<{ filter: number; tag: string; peon: string; pages: JobPage[] } | null>(null);
    useEffect(() => {
        if (pages.data !== null) setShown({ filter, tag, peon, pages: pages.data });
    }, [pages.data]);
    const current = pages.data ?? (shown?.filter === filter && shown.tag === tag && shown.peon === peon ? shown.pages : null);
    const jobs = (current ?? []).flatMap((page) => page.jobs);
    const next = current?.[current.length - 1]?.next ?? null;
    return (
        <>
            <div class="filters" role="group" aria-label="Show">
                {filters.map((entry, index) => (
                    <button
                        key={entry.label}
                        type="button"
                        class={index === filter ? "filter filter-current" : "filter"}
                        aria-pressed={index === filter}
                        onClick={() => {
                            setFilter(index);
                            setBefore([]);
                        }}
                    >
                        {entry.label}
                    </button>
                ))}
                <div class="list-filters">
                    <div class="peon-filter">
                        <label for="history-peon">Peon</label>
                        <select
                            id="history-peon"
                            value={peon}
                            onChange={(event) => {
                                setPeon((event.target as HTMLSelectElement).value);
                                setBefore([]);
                            }}
                        >
                            <option value="">Any peon</option>
                            {peons.map((id) => (
                                <option key={id} value={id}>
                                    {names.key(id)}
                                </option>
                            ))}
                        </select>
                    </div>
                    <form
                        class="tag-filter"
                        role="search"
                        onSubmit={(event) => {
                            event.preventDefault();
                            showTag(typed);
                        }}
                    >
                        <label for="history-tag">Tag</label>
                        <input
                            id="history-tag"
                            type="search"
                            value={typed}
                            maxLength={maxTagLength}
                            autoComplete="off"
                            spellcheck={false}
                            onInput={(event) => {
                                const value = (event.target as HTMLInputElement).value;
                                setTyped(value);
                                if (value === "") showTag("");
                            }}
                        />
                        <button type="submit" class="button button-small" disabled={typed === tag}>
                            Show
                        </button>
                    </form>
                </div>
            </div>
            {tag !== "" && (
                <p class="filter-note" role="status">
                    Only the quests tagged <span class="tag tag-own tag-match">{tag}</span>
                    <button
                        type="button"
                        class="button button-small"
                        onClick={() => {
                            setTyped("");
                            showTag("");
                        }}
                    >
                        Clear
                    </button>
                </p>
            )}
            <ErrorNote error={pages.error} />
            {current === null && pages.error === null && <Loading />}
            {current !== null && jobs.length === 0 && <Empty title={noQuests(filter === 0 ? null : filters[filter]!.label, tag, peon === "" ? null : names.key(peon))} />}
            <div class="list">
                {jobs.map((job) => <JobRow key={job.id} job={job} poolId={poolId} names={names} now={now} tag={tag === "" ? null : tag} />)}
            </div>
            {next !== null && (
                <div class="toolbar">
                    <button type="button" class="button" disabled={pages.data === null} onClick={() => setBefore([...before, next])}>
                        Show older
                    </button>
                </div>
            )}
        </>
    );
}

/** What an empty history says: that there is no quest yet, or none of those it is filtered to: by state, tag and peon. */
function noQuests(state: string | null, tag: string, peon: string | null): string {
    if (state === null && tag === "" && peon === null) return "No quests yet.";
    const which = [state === null ? "" : `${state.toLowerCase()} `, "quests", tag === "" ? "" : ` tagged “${tag}”`, peon === null ? "" : ` run by ${peon}`];
    return `No ${which.join("")}.`;
}

/** What a member brings to the tAIvern: their peons and their quest givers, by the keys of theirs that aren't revoked. */
function holdings(names: PoolNames, accountId: string): string {
    const theirs = names.keys.filter((key) => key.accountId === accountId && key.revokedAt === null);
    const peons = theirs.filter((key) => key.role === "worker").length;
    const questGivers = theirs.filter((key) => key.role === "client").length;
    return `${peons} ${peons === 1 ? "peon" : "peons"}, ${questGivers} ${questGivers === 1 ? "quest giver" : "quest givers"}`;
}

function MembersTab({ pool, names, now, newQuestGiver }: { pool: Pool; names: PoolNames; now: number; newQuestGiver: ComponentChildren }) {
    const me = useMe();
    const owns = me.admin || pool.ownerAccountId === me.account.id;
    const [accountId, setAccountId] = useState("");
    const add = useAction(async () => {
        await api.addMember(pool.id, accountId.trim());
        setAccountId("");
        await names.refresh();
    });
    const remove = useAction(async (memberId: string) => {
        await api.removeMember(pool.id, memberId);
        await names.refresh();
    });
    const questGivers = names.keys.filter((key) => key.role === "client");
    return (
        <>
            <Section title="Members" count={names.members.length}>
                <p class="muted small section-note">
                    Members are the users who share this tAIvern: each sees all its quests, and each one's peons take them. {names.members.length <= 1 ? "So far it is only its owner. " : ""}Quest givers, below, are not members: they are keys, which apps, projects and agents post quests with.
                </p>
                <div class="list">
                    {names.members.map((member) => (
                        <div key={member.accountId} class={member.deletedAt === null ? "row" : "row row-revoked"}>
                            <div class="row-main">
                                <div class="row-title">
                                    {member.name}
                                    {member.accountId === pool.ownerAccountId && <Chip tone="good">Owner</Chip>}
                                    {member.accountId === me.account.id && <Chip tone="quiet">You</Chip>}
                                    {member.deletedAt !== null && <Chip tone="bad">Deleted</Chip>}
                                </div>
                                <div class="row-meta">
                                    {holdings(names, member.accountId)} · joined <Day instant={member.joinedAt} />
                                    {member.deletedAt !== null && (
                                        <>
                                            {" "}
                                            · deleted <Day instant={member.deletedAt} />: their peons and quest givers stay stopped until an admin restores them
                                        </>
                                    )}
                                </div>
                            </div>
                            {owns && member.accountId !== pool.ownerAccountId && (
                                <button type="button" class="button button-small button-danger" disabled={remove.busy} onClick={() => window.confirm(`Remove ${member.name} from ${pool.name}? Their peons stop serving it.`) && remove.run(member.accountId)}>
                                    Remove
                                </button>
                            )}
                        </div>
                    ))}
                </div>
                <ErrorNote error={remove.error} />
                {owns && (
                    <form
                        class="card form inline-form"
                        onSubmit={(event) => {
                            event.preventDefault();
                            void add.run();
                        }}
                    >
                        <label for="member-id">Add a user by their account id</label>
                        <div class="input-row">
                            <input id="member-id" value={accountId} placeholder="Their account id" onInput={(event) => setAccountId((event.target as HTMLInputElement).value)} />
                            <button type="submit" class="button button-primary" disabled={add.busy || accountId.trim() === ""}>
                                Add
                            </button>
                        </div>
                        <p class="muted small field-note">Each user finds their account id on their Keys page, under Your account.</p>
                        <ErrorNote error={add.error} />
                    </form>
                )}
            </Section>

            <Section title="Quest givers" count={questGivers.length}>
                <p class="muted small section-note">The apps, projects and agents that post quests here, each with a key of its own.</p>
                {questGivers.length === 0 && <Empty title="No quest giver posts here yet." />}
                <div class="list">
                    {questGivers.map((key) => (
                        <div key={key.id} class="row">
                            <div class="row-main">
                                <div class="row-title">
                                    {key.name}
                                    {key.revokedAt !== null && <Chip tone="bad">Revoked</Chip>}
                                </div>
                                <div class="row-meta">
                                    {names.account(key.accountId)}'s · made {ago(key.createdAt, now)}
                                </div>
                            </div>
                        </div>
                    ))}
                </div>
                {newQuestGiver}
            </Section>

            <Section title="This tAIvern">
                <div class="id-line">
                    <span class="muted">tAIvern id</span>
                    <code class="id">{pool.id}</code>
                    <Copy text={pool.id} />
                </div>
                <p class="muted small">
                    Opened <Day instant={pool.createdAt} />. Peons name it by this id, and a quest giver's connection string carries it.
                </p>
            </Section>
        </>
    );
}
