// The user's own keys: their peons', their quest givers' and their own, made and revoked here, and the user's account,
// deleted here. A tAIvern's page makes its quest givers' keys with the same form, and shows the new key the same way.

import type { Account, CreatedKey, Key, Pool } from "@taiverns/shared";
import { useEffect, useRef, useState } from "preact/hooks";
import { api } from "../api";
import { Chip, Copy, Empty, ErrorNote, IdLine, Loading, PageHeader, Section } from "../components/ui";
import { useMe } from "../context";
import { ago } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { keyRequest, type OwnRole } from "../key-form";
import { href } from "../router";
import { session } from "../session";
import { roles } from "../words";

const kinds: OwnRole[] = ["worker", "client", "account"];

export function KeysPage() {
    const me = useMe();
    const now = useNow();
    const account = me.account;
    const keys = useLoad(() => (account === null ? Promise.resolve([]) : api.keys(account.id)), [account?.id]);
    const pools = useLoad(() => api.pools(), [me.pools.join(",")]);
    const [created, setCreated] = useState<CreatedKey | null>(null);

    if (account === null) {
        return (
            <main class="page">
                <PageHeader title="Keys" />
                <Empty title="The admin key belongs to no user.">
                    <p>
                        Make users, and their first keys, on <a href={href({ page: "accounts" })}>Users</a>. Make yourself one too, an admin, and open the dashboard with your own key: your tAIverns, keys and peons are then yours.
                    </p>
                </Empty>
            </main>
        );
    }
    const poolNames = new Map((pools.data ?? []).map((pool) => [pool.id, pool.name]));
    return (
        <main class="page">
            <PageHeader title="Your keys">
                <p class="lead">Each peon and each quest giver has a key of its own, so that you can revoke one without touching the others.</p>
            </PageHeader>

            <Section title={account.name}>
                <IdLine label="Your account id" id={account.id} />
                <p class="muted small">Give it to a tAIvern's owner, so that they can add you to it.</p>
            </Section>

            {created !== null && <CreatedNotice created={created} poolName={created.pool === null ? null : (poolNames.get(created.pool) ?? created.pool)} onDone={() => setCreated(null)} />}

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
                                {ofRole.map((key) => (
                                    <KeyRow key={key.id} keyRow={key} poolName={key.pool === null ? null : (poolNames.get(key.pool) ?? "a tAIvern you left")} own={key.id === me.key?.id} now={now} onRevoked={keys.refresh} />
                                ))}
                            </div>
                        </Section>
                    );
                })}

            {me.role === "account" && <DeleteAccount account={account} owned={(pools.data ?? []).filter((pool) => pool.ownerAccountId === account.id)} />}
        </main>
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

function KeyRow({ keyRow, poolName, own, now, onRevoked }: { keyRow: Key; poolName: string | null; own: boolean; now: number; onRevoked: () => Promise<void> }) {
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
export function NewKey({ accountId, onCreated, kinds: offered = kinds, pools = [], pool: chosen }: { accountId: string; onCreated: (key: CreatedKey) => Promise<void>; kinds?: OwnRole[]; pools?: Pool[]; pool?: Pool }) {
    const [open, setOpen] = useState(false);
    const [role, setRole] = useState<OwnRole>(offered[0]!);
    const [name, setName] = useState("");
    const [pool, setPool] = useState("");
    const request = keyRequest({ role, name, pool: chosen?.id ?? pool });
    const create = useAction(async () => {
        const key = await api.createKey(accountId, request!);
        setName("");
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
            {offered.length > 1 ? (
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
            ) : (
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
export function CreatedNotice({ created, poolName, onDone }: { created: CreatedKey; poolName: string | null; onDone: () => void }) {
    // It shows above the page's content, which may be scrolled far below it, as on a tAIvern's Members tab. Centred, so
    // that the sticky top bar hides none of it.
    const notice = useRef<HTMLDivElement>(null);
    useEffect(() => notice.current?.scrollIntoView({ block: "center", behavior: "smooth" }), [created.id]);
    return (
        <div ref={notice} class="card callout callout-good created" role="status">
            <h2>{created.name} is ready</h2>
            <p>
                Copy the key now: it is shown only this once. Lost, it can't be read again; revoke it and make another.
            </p>
            <div class="secret">
                <code>{created.secret}</code>
                <Copy text={created.secret} label="Copy the key" />
            </div>
            {created.role === "worker" && (
                <p class="muted small">
                    Start the peon with it: <code>taiverns worker --server {window.location.origin} --key &lt;this key&gt; --pool &lt;a tAIvern's id&gt;</code>, once for each tAIvern it serves.
                </p>
            )}
            {created.role === "client" && (
                <p class="muted small">
                    The project posts quests to {poolName} with it: through <code>Taiverns.Client</code>, given this server, <code>{window.location.origin}</code>, and the tAIvern's id, <code>{created.pool}</code>; or over HTTP, sending it as <code>Authorization: Bearer &lt;this key&gt;</code>.
                </p>
            )}
            {created.role === "account" && <p class="muted small">It opens this dashboard as you, and manages your keys and tAIverns.</p>}
            <button type="button" class="button" onClick={onDone}>
                I have copied it
            </button>
        </div>
    );
}
