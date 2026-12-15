// For admins: the server's users, with their emails and roles; making a new one, with a first account key that is their
// password; changing their name and email; making a user an admin or an admin a user again (CONTEXT.md, decision 45);
// and deleting and restoring them (decision 44). No one else is shown this page (`opens`, in router.ts).

import type { Account, AccountRole, CreatedKey, Pool } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Chip, ErrorNote, Loading, PageHeader, Section } from "../components/ui";
import { useMe } from "../context";
import { ago, shortId } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { session } from "../session";
import { accountRoles } from "../words";
import { AccountDetails } from "./account";
import { CreatedNotice } from "./keys";

export function AccountsPage() {
    const me = useMe();
    const now = useNow();
    const accounts = useLoad(() => api.accounts(), []);
    const pools = useLoad(() => api.pools(), []);
    const [name, setName] = useState("");
    const [email, setEmail] = useState("");
    const [role, setRole] = useState<AccountRole>("user");
    const [created, setCreated] = useState<CreatedKey | null>(null);
    const create = useAction(async () => {
        const account = await api.createAccount(name.trim(), email.trim(), role);
        const key = await api.createKey(account.id, { role: "account", name: `${account.name}'s password` });
        setName("");
        setEmail("");
        setRole("user");
        setCreated(key);
        await accounts.refresh();
    });
    const changed = async () => {
        await Promise.all([accounts.refresh(), pools.refresh()]);
    };

    const all = accounts.data ?? [];
    const users = all.filter((account) => account.deletedAt === null);
    const deleted = all.filter((account) => account.deletedAt !== null);
    const row = (account: Account) => <AccountRow key={account.id} account={account} owned={(pools.data ?? []).filter((pool) => pool.ownerAccountId === account.id)} own={account.id === me.account.id} now={now} onChanged={changed} />;
    return (
        <main class="page">
            <PageHeader title="Users">
                <p class="lead">Everyone who uses this server is a user, who signs in with their email and a password. An admin is a user too, who also manages the others.</p>
            </PageHeader>

            {created !== null && <CreatedNotice created={created} poolName={null} onDone={() => setCreated(null)} />}

            <form
                class="card form inline-form"
                onSubmit={(event) => {
                    event.preventDefault();
                    void create.run();
                }}
            >
                <label for="account-name">A new user's name</label>
                <input id="account-name" value={name} maxLength={200} placeholder="Their name" onInput={(event) => setName((event.target as HTMLInputElement).value)} />
                <label for="account-email">Their email, to sign in with</label>
                <div class="input-row">
                    <input id="account-email" type="email" value={email} placeholder="name@example.com" onInput={(event) => setEmail((event.target as HTMLInputElement).value)} />
                    <button type="submit" class="button button-primary" disabled={create.busy || name.trim() === "" || email.trim() === ""}>
                        Make a user
                    </button>
                </div>
                <label class="check">
                    <input type="checkbox" checked={role === "admin"} onChange={(event) => setRole((event.target as HTMLInputElement).checked ? "admin" : "user")} />
                    An admin: {accountRoles.admin.meaning}
                </label>
                <p class="muted small">They get a password, an account key shown once: give it to them, with their email.</p>
                <ErrorNote error={create.error} />
            </form>

            <Section title="All users" count={users.length}>
                <ErrorNote error={accounts.error} />
                {accounts.data === null && accounts.error === null && <Loading />}
                <div class="list">{users.map(row)}</div>
            </Section>

            {deleted.length > 0 && (
                <Section title="Deleted users" count={deleted.length}>
                    <p class="muted small section-note">Their keys don't work, and the tAIverns they own are closed to everyone but admins. Restoring a user brings it all back as it was, but for keys revoked on their own.</p>
                    <div class="list">{deleted.map(row)}</div>
                </Section>
            )}
        </main>
    );
}

/** A user, their role and whether they were deleted, and the buttons that change those. An admin doesn't take their own role away here, so as not to lock themselves out by a slip. */
function AccountRow({ account, owned, own, now, onChanged }: { account: Account; owned: Pool[]; own: boolean; now: number; onChanged: () => Promise<void> }) {
    const other: AccountRole = account.role === "admin" ? "user" : "admin";
    const change = useAction(async () => {
        await api.setAccountRole(account.id, other);
        await onChanged();
    });
    const remove = useAction(async () => {
        await api.deleteAccount(account.id);
        // The dashboard's own key belonged to that user, and works no more.
        if (own) session.signOut();
        else await onChanged();
    });
    const restore = useAction(async () => {
        await api.restoreAccount(account.id);
        await onChanged();
    });
    const [editing, setEditing] = useState(false);
    const deleted = account.deletedAt !== null;
    const ownedNames = owned.map((pool) => pool.name).join(", ");
    const warning = [
        `Delete ${account.name}? Their keys stop working at once`,
        owned.length > 0 ? `, and the tAIverns they own close for everyone in them: ${ownedNames}` : "",
        ". Nothing is erased: an admin can restore them.",
        own ? " This dashboard's key is theirs, so it signs out." : "",
    ].join("");
    return (
        <div class={deleted ? "row row-revoked" : "row"}>
            <div class="row-main">
                <div class="row-title">
                    {account.name} <Chip tone={account.role === "admin" ? "good" : "quiet"}>{accountRoles[account.role].label}</Chip>
                    {own && <Chip tone="quiet">You</Chip>}
                    {deleted && <Chip tone="bad">Deleted</Chip>}
                </div>
                <div class="row-meta">
                    {account.email ?? <span class="error-text">no email: they can't sign in</span>} · <code title={account.id}>{shortId(account.id)}</code> · joined {ago(account.createdAt, now)}
                    {deleted && <> · deleted {ago(account.deletedAt!, now)}</>}
                    {owned.length > 0 && <> · owns {ownedNames}</>}
                </div>
                <ErrorNote error={change.error ?? remove.error ?? restore.error} />
                {editing && (
                    <AccountDetails
                        account={account}
                        onChanged={async () => {
                            setEditing(false);
                            await onChanged();
                        }}
                    />
                )}
            </div>
            {deleted
                ? (
                    <button type="button" class="button button-small" disabled={restore.busy} onClick={() => void restore.run()}>
                        Restore
                    </button>
                )
                : (
                    <div class="row-actions">
                        <button type="button" class="button button-small" onClick={() => setEditing(!editing)}>
                            {editing ? "Close" : "Edit"}
                        </button>
                        {!own && (
                            <button type="button" class="button button-small" disabled={change.busy} onClick={() => void change.run()}>
                                {other === "admin" ? "Make an admin" : "Make a user again"}
                            </button>
                        )}
                        <button type="button" class="button button-small button-danger" disabled={remove.busy} onClick={() => window.confirm(warning) && remove.run()}>
                            Delete
                        </button>
                    </div>
                )}
        </div>
    );
}
