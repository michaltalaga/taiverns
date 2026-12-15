// The user's own keys: their peons', their quest givers' and their own, made and revoked here, and the user's account,
// deleted here. A tAIvern's page makes its quest givers' keys with the same form, and shows the new key the same way,
// with how a project or an agent posts quests with it.

import { type Account, type CreatedKey, connectionStringVariable, type Key, type Pool, type Role } from "@taiverns/shared";
import { Fragment } from "preact";
import { useEffect, useRef, useState } from "preact/hooks";
import { api } from "../api";
import { GetTaiverns, MCP_TABS, useWayChoice, wayOf } from "../components/get-taiverns";
import { Chip, Copy, ErrorNote, IdLine, Loading, PageHeader, Section } from "../components/ui";
import { useMe } from "../context";
import { ago } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { CLIENTS, keyRequest, questGiverConnection } from "../key-form";
import { MCP_PORT, mcpCommand, terminalOf } from "../peon-links";
import { session } from "../session";
import { roles } from "../words";

const kinds: Role[] = ["worker", "client", "account"];

export function KeysPage({ onAccountChanged }: { onAccountChanged: () => Promise<void> }) {
    const me = useMe();
    const now = useNow();
    const account = me.account;
    const keys = useLoad(() => api.keys(account.id), [account.id]);
    const pools = useLoad(() => api.pools(), [me.pools.join(",")]);
    const [created, setCreated] = useState<CreatedKey | null>(null);

    const poolNames = new Map((pools.data ?? []).map((pool) => [pool.id, pool.name]));
    return (
        <main class="page">
            <PageHeader title="Your keys">
                <p class="lead">Each peon and each quest giver has a key of its own, so that you can revoke one without touching the others. Your account keys are your passwords.</p>
            </PageHeader>

            {created !== null && <CreatedNotice created={created} poolName={created.pool === null ? null : (poolNames.get(created.pool) ?? created.pool)} servesNames={(created.pools ?? []).map((id) => poolNames.get(id) ?? id)} onDone={() => setCreated(null)} />}

            <NewKey
                accountId={account.id}
                pools={(pools.data ?? []).filter((pool) => me.pools.includes(pool.id))}
                onCreated={async (key) => {
                    setCreated(key);
                    await keys.refresh();
                }}
            />

            <ErrorNote error={keys.error} />
            {keys.data === null && keys.error === null && <Loading />}
            {keys.data !== null &&
                kinds.map((role) => {
                    const ofRole = keys.data!.filter((key) => key.role === role);
                    return (
                        <Section key={role} title={roles[role].plural} count={ofRole.filter((key) => key.revokedAt === null).length}>
                            <p class="muted small section-note">{roles[role].meaning}</p>
                            {ofRole.length === 0 && <p class="muted">None yet.</p>}
                            <div class="list">
                                {ofRole.map((key) => <KeyRow key={key.id} keyRow={key} poolName={key.pool === null ? null : (poolNames.get(key.pool) ?? "a tAIvern you left")} servesNames={key.pools?.map((id) => poolNames.get(id) ?? id) ?? null} own={key.id === me.key?.id} now={now} onRevoked={keys.refresh} />)}
                            </div>
                        </Section>
                    );
                })}

            {/* The keys first, with the page's action, as other pages put theirs under their title; the account after. */}
            <Section title="Your account">
                <IdLine label="Account id" id={account.id} />
                <p class="muted small">Give it to a tAIvern's owner, so that they can add you to it.</p>
                <AccountDetails account={account} onChanged={onAccountChanged} />
            </Section>

            {me.role === "account" && <DeleteAccount account={account} owned={(pools.data ?? []).filter((pool) => pool.ownerAccountId === account.id)} />}
        </main>
    );
}

/** A user's name and email, which they sign in with, as they or an admin change them. */
export function AccountDetails({ account, onChanged }: { account: Account; onChanged: () => Promise<void> }) {
    const [name, setName] = useState(account.name);
    const [email, setEmail] = useState(account.email ?? "");
    const save = useAction(async () => {
        await api.updateAccount(account.id, { name: name.trim(), email: email.trim() });
        await onChanged();
    });
    const unchanged = name.trim() === account.name && email.trim() === (account.email ?? "");
    return (
        <form
            class="form account-details"
            onSubmit={(event) => {
                event.preventDefault();
                void save.run();
            }}
        >
            <label for={`name-${account.id}`}>Name</label>
            <input id={`name-${account.id}`} value={name} maxLength={200} onInput={(event) => setName((event.target as HTMLInputElement).value)} />
            <label for={`email-${account.id}`}>Email, to sign in with</label>
            <input id={`email-${account.id}`} type="email" value={email} placeholder="None yet: they can't sign in" onInput={(event) => setEmail((event.target as HTMLInputElement).value)} />
            <ErrorNote error={save.error} />
            <div class="form-actions">
                <button type="submit" class="button button-small" disabled={save.busy || unchanged || name.trim() === "" || email.trim() === ""}>
                    Save
                </button>
            </div>
        </form>
    );
}

/** The user deletes their own account (CONTEXT.md, decision 44). Only an admin can bring it back. */
function DeleteAccount({ account, owned }: { account: Account; owned: Pool[] }) {
    const remove = useAction(async () => {
        await api.deleteAccount(account.id);
        session.signOut();
    });
    const ownedNames = owned.map((pool) => pool.name).join(", ");
    const closing = owned.length > 0 ? ` The tAIverns you own close for everyone in them: ${ownedNames}.` : "";
    return (
        <Section title="Delete your account">
            <p class="muted small section-note">
                Every key of yours stops working at once, and this dashboard signs out.{closing} Nothing is erased: an admin can restore your account, and all of it comes back.
            </p>
            <button type="button" class="button button-danger" disabled={remove.busy} onClick={() => window.confirm(`Delete your account, ${account.name}?${closing} Only an admin can restore it.`) && remove.run()}>
                Delete your account
            </button>
            <ErrorNote error={remove.error} />
        </Section>
    );
}

/** A key of the user's. <code>servesNames</code>: the names of the tAIverns a peon key has joined, which its peon serves; null for other keys. */
function KeyRow({ keyRow, poolName, servesNames, own, now, onRevoked }: { keyRow: Key; poolName: string | null; servesNames: string[] | null; own: boolean; now: number; onRevoked: () => Promise<void> }) {
    const revoke = useAction(async () => {
        await api.revokeKey(keyRow.accountId, keyRow.id);
        await onRevoked();
    });
    const revoked = keyRow.revokedAt !== null;
    return (
        <div class={revoked ? "row row-revoked" : "row"}>
            <div class="row-main">
                <div class="row-title">
                    {keyRow.name}
                    {own && <Chip tone="good">This dashboard</Chip>}
                    {revoked && <Chip tone="bad">Revoked</Chip>}
                </div>
                <div class="row-meta">
                    {poolName !== null && <>posts to {poolName} · </>}
                    {servesNames !== null && !revoked && <>{servesNames.length === 0 ? "serves no tAIvern yet" : `serves ${servesNames.join(", ")}`} · </>}
                    made {ago(keyRow.createdAt, now)}
                    {revoked && <> · revoked {ago(keyRow.revokedAt!, now)}</>}
                </div>
                <ErrorNote error={revoke.error} />
            </div>
            {!revoked && !own && (
                <button type="button" class="button button-small button-danger" disabled={revoke.busy} onClick={() => window.confirm(`Revoke ${keyRow.name}? Whatever uses it stops working at once.`) && revoke.run()}>
                    Revoke
                </button>
            )}
        </div>
    );
}

/**
 * The form for a new key of the user's own. The keys page offers every kind, and a quest giver key's tAIvern to choose;
 * a tAIvern's page offers only a quest giver key, with that tAIvern already chosen.
 */
export function NewKey({ accountId, onCreated, kinds: offered = kinds, pools = [], pool: chosen }: { accountId: string; onCreated: (key: CreatedKey) => Promise<void>; kinds?: Role[]; pools?: Pool[]; pool?: Pool }) {
    const [open, setOpen] = useState(false);
    const [role, setRole] = useState<Role>(offered[0]!);
    const [name, setName] = useState("");
    const [pool, setPool] = useState("");
    // The tAIverns a peon key joins: none ticked, it joins them later, on each one's Peons tab.
    const [serves, setServes] = useState<string[]>([]);
    const request = keyRequest({ role, name, pool: chosen?.id ?? pool, pools: serves });
    const create = useAction(async () => {
        const key = await api.createKey(accountId, request!);
        setName("");
        setServes([]);
        setOpen(false);
        await onCreated(key);
    });
    const title = offered.length === 1 ? `Make a ${roles[offered[0]!].label.toLowerCase()}` : "Make a key";
    if (!open) {
        return (
            <div class="toolbar">
                <button type="button" class="button button-primary" onClick={() => setOpen(true)}>
                    {title}
                </button>
            </div>
        );
    }
    return (
        <form
            class="card form"
            onSubmit={(event) => {
                event.preventDefault();
                void create.run();
            }}
        >
            <h2>{title}</h2>
            {offered.length > 1
                ? (
                    <fieldset class="choices">
                        <legend>For</legend>
                        {offered.map((kind) => (
                            <label key={kind} class={kind === role ? "choice choice-current" : "choice"}>
                                <input type="radio" name="role" value={kind} checked={kind === role} onChange={() => setRole(kind)} />
                                <span class="choice-label">{roles[kind].label}</span>
                                <span class="muted small">{roles[kind].meaning}</span>
                            </label>
                        ))}
                    </fieldset>
                )
                : (
                    <p class="muted small">
                        {roles[role].meaning}
                        {chosen !== undefined && role === "client" && <> It posts to {chosen.name}.</>}
                    </p>
                )}
            <label for="key-name">Name</label>
            <input id="key-name" value={name} maxLength={200} placeholder={role === "worker" ? "The desktop's GPU" : role === "client" ? "My image app" : "My laptop's browser"} onInput={(event) => setName((event.target as HTMLInputElement).value)} />
            {role === "client" && chosen === undefined && (
                <>
                    <label for="key-pool">The tAIvern it posts to</label>
                    <select id="key-pool" value={pool} onChange={(event) => setPool((event.target as HTMLSelectElement).value)}>
                        <option value="">Choose a tAIvern</option>
                        {pools.map((entry) => (
                            <option key={entry.id} value={entry.id}>
                                {entry.name}
                            </option>
                        ))}
                    </select>
                </>
            )}
            {role === "worker" && (
                <fieldset class="choices">
                    <legend>The tAIverns it serves</legend>
                    {pools.length === 0 && <p class="muted small">You belong to no tAIvern yet.</p>}
                    {pools.map((entry) => (
                        <label key={entry.id} class="check">
                            <input type="checkbox" checked={serves.includes(entry.id)} onChange={(event) => setServes((event.target as HTMLInputElement).checked ? [...serves, entry.id] : serves.filter((id) => id !== entry.id))} />
                            <span>{entry.name}</span>
                        </label>
                    ))}
                    <p class="muted small">Add the peon to others, or remove it, later on each tAIvern's Peons tab: it follows without being started again.</p>
                </fieldset>
            )}
            <ErrorNote error={create.error} />
            <div class="form-actions">
                <button type="submit" class="button button-primary" disabled={create.busy || request === null}>
                    Make it
                </button>
                <button type="button" class="button" onClick={() => setOpen(false)}>
                    Cancel
                </button>
            </div>
        </form>
    );
}

/** A new key's secret, shown this once: the server keeps only its hash. */
export function CreatedNotice({ created, poolName, servesNames = [], onDone }: { created: CreatedKey; poolName: string | null; servesNames?: string[]; onDone: () => void }) {
    // It shows above the page's content, which may be scrolled far below it, as on a tAIvern's Members tab. Centred, so
    // that the sticky top bar hides none of it.
    const notice = useRef<HTMLDivElement>(null);
    useEffect(() => notice.current?.scrollIntoView({ block: "center", behavior: "smooth" }), [created.id]);
    // A quest giver's project needs the server and the tAIvern as well as the key: they go to it as one string.
    const connection = questGiverConnection(window.location.origin, created);
    return (
        <div ref={notice} class="card callout callout-good created" role="status">
            <h2>{created.name} is ready</h2>
            <p>
                {connection === null
                    ? "Copy the key now: it is shown only this once. Lost, it can't be read again; revoke it and make another."
                    : "Copy its connection string now: it holds the key, which is shown only this once. Lost, it can't be read again; revoke the key and make another."}
            </p>
            <div class="secret">
                <code>{connection ?? created.secret}</code>
                <Copy text={connection ?? created.secret} label={connection === null ? "Copy the key" : "Copy the connection string"} />
            </div>
            {created.role === "worker" && (
                <p class="muted small">
                    Start the peon with it: <code>taiverns worker --server {window.location.origin} --key &lt;this key&gt;</code>. It serves {servesNames.length === 0 ? "no tAIvern yet" : servesNames.join(", ")}: add it to others, or remove it, on each tAIvern's Peons tab, and it follows without being started again.
                </p>
            )}
            {connection !== null && <QuestGiverSetup connection={connection} poolName={poolName} />}
            {created.role === "account" && <p class="muted small">It is a password: with its user's email, it signs in to this dashboard. It also manages their keys and tAIverns.</p>}
            <button type="button" class="button" onClick={onDone}>
                I have copied it
            </button>
        </div>
    );
}

/**
 * How a new quest giver key's connection string is used, while it is still shown: in a project's code, with a client; or
 * by an agent, such as Claude Code, through taiverns mcp, which comes in the same program as the peon, and needs no GPU
 * (CONTEXT.md, decision 58). Its command carries the connection string, so it too is shown this once.
 */
function QuestGiverSetup({ connection, poolName }: { connection: string; poolName: string | null }) {
    const [choice, choose] = useWayChoice(MCP_TABS);
    const way = wayOf(choice);
    const start = mcpCommand(connection, way);
    return (
        <div class="invite-ways quest-giver-setup">
            <div class="card invite-way">
                <h3>In a project's code</h3>
                <p class="small">
                    Set it as the project's <code>{connectionStringVariable}</code> environment variable, and add a client to the project:
                </p>
                {CLIENTS.map((client) => (
                    <Fragment key={client.name}>
                        <p class="small muted">In {client.platform}, {client.name}:</p>
                        <pre class="command">{client.install}</pre>
                        <Copy text={client.install} label="Copy the command" />
                    </Fragment>
                ))}
                <p class="small muted">
                    <code>new TaivernsClient()</code> reads it there, and posts quests to {poolName}. Over HTTP, the key is the part before the <code>@</code>, sent as <code>Authorization: Bearer &lt;the key&gt;</code>.
                </p>
            </div>
            <div class="card invite-way">
                <h3>For an agent, such as Claude Code</h3>
                <p class="small">
                    <code>taiverns mcp</code> posts its quests: one for {poolName} on the agent's machine, which every session there shares, and which needs no GPU. First get tAIverns, on that machine:
                </p>
                <GetTaiverns tabs={MCP_TABS} what="tAIverns" choice={choice} onChoose={choose} />
                <p class="small">Then start it, in {terminalOf(way)}, and leave it running:</p>
                <pre class="command">{start}</pre>
                <Copy text={start} label="Copy the command" />
                <p class="small muted">
                    As it starts, it prints the line that adds it to Claude Code, once for every project, with its token: <code>claude mcp add -s user --transport http taiverns http://localhost:{MCP_PORT}/mcp --header "Authorization: Bearer &lt;token&gt;"</code>. An agent then posts quests, and has their loot saved into a folder it names.
                </p>
            </div>
        </div>
    );
}
