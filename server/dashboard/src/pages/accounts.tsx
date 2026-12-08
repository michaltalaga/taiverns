// For admins: the server's users and their roles, making a new one with a first key to open the dashboard with, and
// making a user an admin or an admin a user again. No one else is shown this page (`opens`, in router.ts).

import type { Account, AccountRole, CreatedKey } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Chip, ErrorNote, Loading, PageHeader, Section } from "../components/ui";
import { useMe } from "../context";
import { ago, shortId } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { accountRoles } from "../words";
import { CreatedNotice } from "./keys";

export function AccountsPage() {
    const now = useNow();
    const accounts = useLoad(() => api.accounts(), []);
    const [name, setName] = useState("");
    const [role, setRole] = useState<AccountRole>("user");
    const [created, setCreated] = useState<CreatedKey | null>(null);
    const create = useAction(async () => {
        const account = await api.createAccount(name.trim(), role);
        const key = await api.createKey(account.id, { role: "account", name: `${account.name}'s first key` });
        setName("");
        setRole("user");
        setCreated(key);
        await accounts.refresh();
    });

    return (
        <main class="page">
            <PageHeader title="Users">
                <p class="lead">Everyone who uses this server is a user, with an account. An admin is a user too, who also manages the others. Until signing in comes, a user opens the dashboard with their account key.</p>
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
                <div class="input-row">
                    <input id="account-name" value={name} maxLength={200} placeholder="Their name" onInput={(event) => setName((event.target as HTMLInputElement).value)} />
                    <button type="submit" class="button button-primary" disabled={create.busy || name.trim() === ""}>
                        Make a user
                    </button>
                </div>
                <label class="check">
                    <input type="checkbox" checked={role === "admin"} onChange={(event) => setRole((event.target as HTMLInputElement).checked ? "admin" : "user")} />
                    An admin: {accountRoles.admin.meaning}
                </label>
                <p class="muted small">They get an account key, shown once, to open the dashboard with.</p>
                <ErrorNote error={create.error} />
            </form>

            <Section title="All users" count={accounts.data?.length}>
                <ErrorNote error={accounts.error} />
                {accounts.data === null && accounts.error === null && <Loading />}
                <div class="list">
                    {(accounts.data ?? []).map((account) => (
                        <AccountRow key={account.id} account={account} now={now} onChanged={accounts.refresh} />
                    ))}
                </div>
            </Section>
        </main>
    );
}

/** A user, their role, and the button that changes it. An admin doesn't take their own role away here, so as not to lock themselves out by a slip. */
function AccountRow({ account, now, onChanged }: { account: Account; now: number; onChanged: () => Promise<void> }) {
    const me = useMe();
    const yourself = account.id === me.account?.id;
    const other: AccountRole = account.role === "admin" ? "user" : "admin";
    const change = useAction(async () => {
        await api.setAccountRole(account.id, other);
        await onChanged();
    });
    return (
        <div class="row">
            <div class="row-main">
                <div class="row-title">
                    {account.name} <Chip tone={account.role === "admin" ? "good" : "quiet"}>{accountRoles[account.role].label}</Chip>
                    {yourself && <Chip tone="quiet">You</Chip>}
                </div>
                <div class="row-meta">
                    <code title={account.id}>{shortId(account.id)}</code> · joined {ago(account.createdAt, now)}
                </div>
                <ErrorNote error={change.error} />
            </div>
            {!yourself && (
                <button type="button" class="button button-small" disabled={change.busy} onClick={() => void change.run()}>
                    {other === "admin" ? "Make an admin" : "Make a user again"}
                </button>
            )}
        </div>
    );
}
