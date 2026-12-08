// The user's tAIverns at a glance, the public ones they may join, and opening a new one; for an admin, every tAIvern,
// and opening one for a user.

import type { Pool } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Chip, Copy, Empty, ErrorNote, Loading, PageHeader, Section } from "../components/ui";
import { reaches, useMe } from "../context";
import { useAction, useLoad } from "../hooks";
import { poolRequest } from "../pool-form";
import { href } from "../router";

export function Home({ onPoolsChanged }: { onPoolsChanged: () => Promise<void> }) {
    const me = useMe();
    const pools = useLoad(() => api.pools(), [me.pools.join(",")], 30_000);
    const [opening, setOpening] = useState(false);
    const mine = (pools.data ?? []).filter((pool) => reaches(me, pool.id));
    const others = (pools.data ?? []).filter((pool) => !reaches(me, pool.id));
    const changed = async () => {
        await onPoolsChanged();
        await pools.refresh();
    };

    return (
        <main class="page">
            <PageHeader title={me.role === "admin" ? "All tAIverns" : "Your tAIverns"}>
                <p class="lead">A tAIvern is a group of users who share a queue of quests and the peons that run them.</p>
            </PageHeader>
            <ErrorNote error={pools.error} />
            {pools.data === null && pools.error === null && <Loading />}

            {(me.role === "account" || me.role === "admin") && (
                <div class="toolbar">
                    {!opening && (
                        <button type="button" class="button button-primary" onClick={() => setOpening(true)}>
                            Open a tAIvern
                        </button>
                    )}
                </div>
            )}
            {opening && <OpenPool onDone={() => setOpening(false)} onOpened={changed} />}

            {pools.data !== null && mine.length === 0 && (
                <Empty title={me.role === "admin" ? "No tAIvern has been opened yet." : "You don't belong to any tAIvern yet."}>
                    {me.role === "account" && me.account !== null && (
                        <>
                            <p>Open one of your own, or ask a tAIvern's owner to add you. They need your account id:</p>
                            <p class="id-line">
                                <code class="id">{me.account.id}</code>
                                <Copy text={me.account.id} />
                            </p>
                        </>
                    )}
                </Empty>
            )}
            <div class="pool-grid">
                {mine.map((pool) => (
                    <PoolCard key={pool.id} pool={pool} />
                ))}
            </div>

            {others.length > 0 && (
                <Section title="Public tAIverns you can join" count={others.length}>
                    <div class="list">
                        {others.map((pool) => (
                            <JoinRow key={pool.id} pool={pool} onJoined={changed} />
                        ))}
                    </div>
                </Section>
            )}
        </main>
    );
}

function PoolCard({ pool }: { pool: Pool }) {
    const me = useMe();
    const board = useLoad(() => api.board(pool.id), [pool.id], 10_000);
    const view = board.data;
    const online = view?.workers.filter((worker) => worker.activity !== "offline").length ?? 0;
    const working = view?.workers.filter((worker) => worker.activity === "working").length ?? 0;
    return (
        <a class="card pool-card" href={href({ page: "pool", poolId: pool.id, tab: "board" })}>
            <header>
                <h2>{pool.name}</h2>
                <div class="chips">
                    <Chip tone="quiet">{pool.public ? "Public" : "Private"}</Chip>
                    {pool.ownerAccountId === me.account?.id && <Chip tone="good">Yours</Chip>}
                </div>
            </header>
            {view === null ? (
                <p class="muted small">{board.error?.message ?? "Loading…"}</p>
            ) : (
                <dl class="pool-stats">
                    <div>
                        <dt>Waiting</dt>
                        <dd class={view.counts.queued > 0 ? "value-waiting" : ""}>{view.counts.queued}</dd>
                    </div>
                    <div>
                        <dt>In progress</dt>
                        <dd class={view.counts.leased + view.counts.running > 0 ? "value-active" : ""}>{view.counts.leased + view.counts.running}</dd>
                    </div>
                    <div>
                        <dt>Peons online</dt>
                        <dd>
                            {online}
                            <span class="muted small"> of {view.workers.length}</span>
                        </dd>
                    </div>
                    <div>
                        <dt>Done, 24 h</dt>
                        <dd>{view.lastDay.succeeded}</dd>
                    </div>
                </dl>
            )}
            {view !== null && (
                <p class="muted small pool-card-foot">
                    {working > 0 ? `${working} peon${working === 1 ? " is" : "s are"} on a quest` : online > 0 ? "Peons are online and waiting" : view.workers.length === 0 ? "No peon has joined yet" : "No peon is online"}
                    {view.lastDay.failed > 0 && ` · ${view.lastDay.failed} failed in 24 h`}
                </p>
            )}
        </a>
    );
}

function JoinRow({ pool, onJoined }: { pool: Pool; onJoined: () => Promise<void> }) {
    const me = useMe();
    const join = useAction(async () => {
        await api.join(pool.id);
        await onJoined();
    });
    return (
        <div class="row">
            <div class="row-main">
                <div class="row-title">{pool.name}</div>
                <ErrorNote error={join.error} />
            </div>
            {me.role === "account" && (
                <button type="button" class="button" disabled={join.busy} onClick={() => join.run()}>
                    Join
                </button>
            )}
        </div>
    );
}

/** The form for a new tAIvern. A user's is their own; an admin, whose key belongs to no account, chooses the user who owns it. */
function OpenPool({ onDone, onOpened }: { onDone: () => void; onOpened: () => Promise<void> }) {
    const me = useMe();
    const [name, setName] = useState("");
    const [isPublic, setPublic] = useState(false);
    const [owner, setOwner] = useState("");
    const request = poolRequest({ name, public: isPublic, owner }, me.role);
    const open = useAction(async () => {
        const pool = await api.openPool(request!);
        await onOpened();
        onDone();
        window.location.hash = href({ page: "pool", poolId: pool.id, tab: "board" });
    });
    return (
        <form
            class="card form"
            onSubmit={(event) => {
                event.preventDefault();
                void open.run();
            }}
        >
            <h2>Open a tAIvern</h2>
            <label for="pool-name">Name</label>
            <input id="pool-name" value={name} maxLength={200} placeholder="My machines" onInput={(event) => setName((event.target as HTMLInputElement).value)} />
            {me.role === "admin" && <OwnerChoice owner={owner} onChoose={setOwner} />}
            <label class="check">
                <input type="checkbox" checked={isPublic} onChange={(event) => setPublic((event.target as HTMLInputElement).checked)} />
                {me.role === "admin" ? "Public: anyone may join. Leave it off for its owner to invite only those they choose." : "Public: anyone may join. Leave it off to invite only those you choose."}
            </label>
            <ErrorNote error={open.error} />
            <div class="form-actions">
                <button type="submit" class="button button-primary" disabled={open.busy || request === null}>
                    Open it
                </button>
                <button type="button" class="button" onClick={onDone}>
                    Cancel
                </button>
            </div>
        </form>
    );
}

/** For an admin: the user who owns the new tAIvern, from the server's users. */
function OwnerChoice({ owner, onChoose }: { owner: string; onChoose: (accountId: string) => void }) {
    const accounts = useLoad(() => api.accounts(), []);
    // A deleted user owns nothing new until an admin restores them (CONTEXT.md, decision 44).
    const users = accounts.data?.filter((account) => account.deletedAt === null) ?? null;
    return (
        <>
            {users !== null && users.length === 0 ? (
                <p class="muted small">
                    A user owns it, and there is none yet. <a href={href({ page: "accounts" })}>Make a user</a> first.
                </p>
            ) : (
                <>
                    <label for="pool-owner">Its owner</label>
                    <select id="pool-owner" value={owner} disabled={users === null} onChange={(event) => onChoose((event.target as HTMLSelectElement).value)}>
                        <option value="">{users === null ? "Loading the users…" : "Choose a user"}</option>
                        {(users ?? []).map((account) => (
                            <option key={account.id} value={account.id}>
                                {account.name}
                            </option>
                        ))}
                    </select>
                </>
            )}
            <ErrorNote error={accounts.error} />
        </>
    );
}
