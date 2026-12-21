// How a machine becomes a peon with a key of its own, and no key copied to it (CONTEXT.md, decision 38): a tAIvern's
// owner invites one with a join link, a user approves a peon's pairing code, and a join link opened in a browser says
// what to do with it.

import type { CreatedJoinLink, JoinLink, Key, Pairing, Pool } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { GetTaiverns, PEON_TABS, useWayChoice, wayOf } from "../components/get-taiverns";
import { Chip, Copy, Empty, ErrorNote, Fact, Facts, Loading, PageHeader, Section } from "../components/ui";
import { type PoolNames, reaches, useMe } from "../context";
import { ago } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { joinCommand, joinLink, joinLinkState, pairCommand, type PeonWay, terminalOf } from "../peon-links";
import { pairedAgain, replaceablePeons } from "../peons";
import { href } from "../router";
import { Logo } from "./sign-in";

/** A tAIvern's owner invites a peon: a join link for their own machine, or pairing for any machine. */
export function InvitePeon({ pool, names, now }: { pool: Pool; names: PoolNames; now: number }) {
    const links = useLoad(() => api.joinLinks(pool.id), [pool.id], 15_000);
    // A new link is shown once: the server keeps only its code's hash.
    const [made, setMade] = useState<CreatedJoinLink | null>(null);
    const make = useAction(async () => {
        setMade(await api.createJoinLink(pool.id));
        await links.refresh();
    });
    const revoke = useAction(async (link: JoinLink) => {
        await api.revokeJoinLink(pool.id, link.id);
        if (made?.id === link.id) setMade(null);
        await links.refresh();
    });
    const origin = window.location.origin;
    const [choice, choose] = useWayChoice(PEON_TABS);
    const way = wayOf(choice);
    return (
        <Section title="Invite a peon" id="invite">
            <p class="muted small section-note">A peon is a machine with a GPU that takes this tAIvern's quests. It gets a key of its own, so that no key is copied to it.</p>
            <h3 class="invite-step">1. Get the peon, on that machine</h3>
            <GetTaiverns tabs={PEON_TABS} what="the peon" choice={choice} onChoose={choose} />
            <h3 class="invite-step">2. Start it, in one of two ways</h3>
            <div class="invite-ways">
                <div class="card invite-way">
                    <h3>A join link, for your own machine</h3>
                    <p class="small">
                        The machine trades it for a peon key of its own, in {names.account(pool.ownerAccountId)}'s account, and serves {pool.name}. A link works once, within an hour.
                    </p>
                    {made === null
                        ? (
                            <div class="toolbar">
                                <button type="button" class="button button-primary" disabled={make.busy} onClick={() => void make.run()}>
                                    Make a join link
                                </button>
                            </div>
                        )
                        : <MadeLink made={made} way={way} onDone={() => setMade(null)} />}
                    <ErrorNote error={make.error} />
                </div>
                <div class="card invite-way">
                    <h3>Pairing, for any machine</h3>
                    <p class="small">
                        Open {terminalOf(way)} on the machine and run this. It shows a code: enter it on <a href={href({ page: "pair" })}>Pair a peon</a>, signed in as the peon's owner, and pick the tAIverns it serves.
                    </p>
                    <pre class="command">{pairCommand(origin, way)}</pre>
                    <Copy text={pairCommand(origin, way)} label="Copy the command" />
                </div>
            </div>
            <ErrorNote error={links.error} />
            {(links.data ?? []).length > 0 && (
                <div class="list">
                    {links.data!.map((link) => <JoinLinkRow key={link.id} link={link} names={names} now={now} busy={revoke.busy} onRevoke={() => void revoke.run(link)} />)}
                </div>
            )}
            <ErrorNote error={revoke.error} />
            <p class="muted small">
                For scripts, where nobody is at the machine, a peon still starts with a peon key from <a href={href({ page: "keys" })}>your keys</a>, which serves the tAIverns picked when it is made and those it is added to here: <code>taiverns worker --server {origin} --key &lt;the peon key&gt;</code>.
            </p>
        </Section>
    );
}

function MadeLink({ made, way, onDone }: { made: CreatedJoinLink; way: PeonWay | null; onDone: () => void }) {
    const command = joinCommand(joinLink(window.location.origin, made.code), way);
    return (
        <div class="callout callout-good" role="status">
            <p class="small">Open {terminalOf(way)} on the machine and run this. Copy it now: the link is shown only this once.</p>
            <pre class="command">{command}</pre>
            <div class="form-actions">
                <Copy text={command} label="Copy the command" />
                <button type="button" class="button" onClick={onDone}>
                    Done
                </button>
            </div>
        </div>
    );
}

function JoinLinkRow({ link, names, now, busy, onRevoke }: { link: JoinLink; names: PoolNames; now: number; busy: boolean; onRevoke: () => void }) {
    const state = joinLinkState(link, now);
    return (
        <div class="row">
            <div class="row-main">
                <div class="row-title">
                    {state === "used" ? link.machine : "A join link"}
                    {state === "unused" && <Chip tone="waiting">Unused</Chip>}
                    {state === "used" && <Chip tone="good">Joined</Chip>}
                    {state === "expired" && <Chip tone="quiet">Expired</Chip>}
                </div>
                <div class="row-meta">
                    {state === "used" && (
                        <>
                            joined {ago(link.usedAt!, now)}, as a peon of {names.account(link.accountId)}'s · its key is on their keys page
                        </>
                    )}
                    {state === "unused" && <>made {ago(link.createdAt, now)} · expires {ago(link.expiresAt, now)}</>}
                    {state === "expired" && <>made {ago(link.createdAt, now)} · expired unused</>}
                </div>
            </div>
            {state === "unused" && (
                <button type="button" class="button button-small button-danger" disabled={busy} onClick={onRevoke}>
                    Revoke
                </button>
            )}
        </div>
    );
}

/**
 * A user approves a peon that shows a pairing code: its key goes into their account, for the tAIverns they pick; or, for
 * one of their peons paired again, it takes that peon's place and keeps its tAIverns and history.
 */
export function PairPage() {
    const me = useMe();
    const now = useNow();
    const pools = useLoad(() => api.pools(), [me.pools.join(",")]);
    const keys = useLoad(() => (me.role === "account" ? api.keys(me.account.id) : Promise.resolve([])), [me.role, me.account.id]);
    const theirs = (pools.data ?? []).filter((pool) => me.role === "account" && reaches(me, pool.id));
    const peons = replaceablePeons(keys.data ?? []);
    const [code, setCode] = useState("");
    const [found, setFound] = useState<{ code: string; pairing: Pairing } | null>(null);
    const [picked, setPicked] = useState<string[]>([]);
    const [replaced, setReplaced] = useState<Key | null>(null);
    const [approved, setApproved] = useState<{ pairing: Pairing; replaced: Key | null } | null>(null);
    const find = useAction(async () => {
        const pairing = await api.findPairing(code);
        setFound({ code, pairing });
        setPicked(theirs.length === 1 ? [theirs[0]!.id] : []);
        setReplaced(pairedAgain(peons, pairing.machine));
        setApproved(null);
    });
    const approve = useAction(async (pairing: { code: string }) => {
        setApproved({ pairing: await api.approvePairing(pairing.code, replaced === null ? { pools: picked } : { replaces: replaced.id }), replaced });
        setFound(null);
        setCode("");
        await keys.refresh();
    });
    const header = (
        <PageHeader title="Pair a peon">
            <p class="lead">
                A peon started with <code>{pairCommand(window.location.origin)}</code>, and no key, shows a code. Enter it here to give that machine a peon key of its own, in your account.
            </p>
        </PageHeader>
    );
    if (me.role !== "account") {
        return (
            <main class="page">
                {header}
                <Empty title="Only a user approves a peon.">
                    <p>Its key goes into the account of whoever approves it: sign in with your account key.</p>
                </Empty>
            </main>
        );
    }
    const poolName = (id: string) => (pools.data ?? []).find((pool) => pool.id === id)?.name ?? id;
    const serves = (ids: readonly string[]) => (ids.length === 0 ? "no tAIvern yet" : ids.map(poolName).join(", "));
    return (
        <main class="page">
            {header}
            {approved !== null && <Approved pairing={approved.pairing} replaced={approved.replaced} serves={serves} poolName={poolName} />}
            {found === null
                ? (
                    <form
                        class="card form"
                        onSubmit={(event) => {
                            event.preventDefault();
                            void find.run();
                        }}
                    >
                        <label for="pairing-code">The code the peon shows</label>
                        <div class="input-row">
                            <input id="pairing-code" class="code-input" value={code} placeholder="ABCD-EFGH" autoComplete="off" autoCapitalize="characters" spellcheck={false} onInput={(event) => setCode((event.target as HTMLInputElement).value)} />
                            <button type="submit" class="button button-primary" disabled={find.busy || code.trim() === ""}>
                                Find the peon
                            </button>
                        </div>
                        <ErrorNote error={find.error} />
                    </form>
                )
                : (
                    <div class="card callout callout-warning pairing">
                        <h2>Approve {found.pairing.machine}?</h2>
                        <Facts>
                            <Fact label="Machine">{found.pairing.machine}</Fact>
                            <Fact label="Connects from">{found.pairing.from ?? "Unknown"}</Fact>
                            <Fact label="Code expires">{ago(found.pairing.expiresAt, now)}</Fact>
                        </Facts>
                        <p>
                            <strong>Approve only a peon you started yourself, just now.</strong> Approving gives this machine a peon key in your account: it takes the quests of the tAIverns it serves, and sees what they hold. If someone sent you this code, don't approve it.
                        </p>
                        {peons.length > 0 && (
                            <fieldset class="choices">
                                <legend>Which peon it is</legend>
                                <label class="check">
                                    <input type="radio" name="replaces" checked={replaced === null} onChange={() => setReplaced(null)} />
                                    <span>A new peon</span>
                                </label>
                                {peons.map((peon) => (
                                    <label key={peon.id} class="check">
                                        <input type="radio" name="replaces" checked={replaced?.id === peon.id} onChange={() => setReplaced(peon)} />
                                        <span>
                                            {peon.name}
                                            <span class="muted small"> · serves {serves(peon.pools ?? [])}</span>
                                        </span>
                                    </label>
                                ))}
                                <p class="muted small">
                                    Pick one of your peons for the same machine paired again, as after a reinstall or at the server's new address: it keeps that peon's name, tAIverns and history, and the key that peon had stops working.
                                </p>
                            </fieldset>
                        )}
                        {replaced !== null ? null : pools.data === null ? <Loading /> : theirs.length === 0
                            ? (
                                <p>
                                    You belong to no tAIvern yet, so there is nothing for it to serve: <a href="#/">open one</a> first.
                                </p>
                            )
                            : (
                                <fieldset class="choices">
                                    <legend>The tAIverns it serves</legend>
                                    {theirs.map((pool) => (
                                        <label key={pool.id} class="check">
                                            <input type="checkbox" checked={picked.includes(pool.id)} onChange={(event) => setPicked((event.target as HTMLInputElement).checked ? [...picked, pool.id] : picked.filter((id) => id !== pool.id))} />
                                            <span>
                                                {pool.name}
                                                {pool.ownerAccountId !== me.account.id && <span class="muted small"> · you are a member</span>}
                                            </span>
                                        </label>
                                    ))}
                                    <p class="muted small">Add it to others, or remove it, later on each tAIvern's Peons tab: it follows without being started again.</p>
                                </fieldset>
                            )}
                        <ErrorNote error={keys.error} />
                        <ErrorNote error={approve.error} />
                        <div class="form-actions">
                            <button type="button" class="button button-primary" disabled={approve.busy || (replaced === null && picked.length === 0)} onClick={() => void approve.run(found)}>
                                Approve
                            </button>
                            <button
                                type="button"
                                class="button"
                                onClick={() => {
                                    setFound(null);
                                    approve.clear();
                                }}
                            >
                                Not this one
                            </button>
                        </div>
                    </div>
                )}
        </main>
    );
}

/** What approving did: a new peon, and the tAIverns it serves; or one of the user's peons, paired again on its machine. */
function Approved({ pairing, replaced, serves, poolName }: { pairing: Pairing; replaced: Key | null; serves: (ids: readonly string[]) => string; poolName: (id: string) => string }) {
    const firstPool = replaced === null ? pairing.pools?.[0] : replaced.pools?.[0];
    return (
        <div class="card callout callout-good" role="status">
            {replaced === null
                ? (
                    <>
                        <h2>{pairing.machine} is your peon</h2>
                        <p>
                            It gets its key the next time it asks, within seconds, and serves {serves(pairing.pools ?? [])}. Its key is on <a href={href({ page: "keys" })}>your keys</a>, where you can revoke it.
                        </p>
                    </>
                )
                : (
                    <>
                        <h2>{replaced.name} is paired again</h2>
                        <p>
                            {pairing.machine} gets its key the next time it asks, within seconds, and serves {serves(replaced.pools ?? [])} as before, with its history. The key it had before stops working.
                        </p>
                    </>
                )}
            {firstPool !== undefined && <a href={href({ page: "pool", poolId: firstPool, tab: "workers" })}>See it among {poolName(firstPool)}'s peons ›</a>}
        </div>
    );
}

/**
 * A join link opened in a browser, signed in or not. The code stays in the address after the #, which the browser never
 * sends: opening the link used nothing up, and the page only says what to run on the machine.
 */
export function JoinLinkPage({ code }: { code: string }) {
    const [choice, choose] = useWayChoice(PEON_TABS);
    const way = wayOf(choice);
    const command = joinCommand(joinLink(window.location.origin, code), way);
    return (
        <main class="sign-in">
            <div class="sign-in-card card join-card">
                <Logo large />
                <h1>A join link for a peon</h1>
                <p>It makes a machine with a GPU a peon of a tAIvern. On that machine, first get the peon:</p>
                <GetTaiverns tabs={PEON_TABS} what="the peon" choice={choice} onChoose={choose} />
                <p>Then open {terminalOf(way)} and run this:</p>
                <pre class="command">{command}</pre>
                <Copy text={command} label="Copy the command" />
                <p class="muted small">It works once, within an hour of being made. Opening it here used nothing up.</p>
                <p class="small">
                    <a href="#/">Open the dashboard</a>
                </p>
            </div>
        </main>
    );
}
