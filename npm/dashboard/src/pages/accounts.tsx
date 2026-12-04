// For admins: the server's patrons, and making a new one with a first key to open the dashboard with.

import type { CreatedKey } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Empty, ErrorNote, Loading, PageHeader, Section } from "../components/ui";
import { useMe } from "../context";
import { ago, shortId } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { CreatedNotice } from "./keys";

export function AccountsPage() {
    const me = useMe();
    const now = useNow();
    const accounts = useLoad(() => api.accounts(), []);
    const [name, setName] = useState("");
    const [created, setCreated] = useState<CreatedKey | null>(null);
    const create = useAction(async () => {
        const account = await api.createAccount(name.trim());
        const key = await api.createKey(account.id, { role: "account", name: `${account.name}'s first key` });
        setName("");
        setCreated(key);
        await accounts.refresh();
    });

    if (me.role !== "admin") {
        return (
            <main class="page">
                <PageHeader title="Patrons" />
                <Empty title="Only an admin makes patrons." />
            </main>
        );
    }
    return (
        <main class="page">
            <PageHeader title="Patrons">
                <p class="lead">Everyone who uses this server is a patron, with an account. Until signing in comes, a patron opens the dashboard with their patron key.</p>
            </PageHeader>

            {created !== null && <CreatedNotice created={created} poolName={null} onDone={() => setCreated(null)} />}

            <form
                class="card form inline-form"
                onSubmit={(event) => {
                    event.preventDefault();
                    void create.run();
                }}
            >
                <label for="account-name">A new patron's name</label>
                <div class="input-row">
                    <input id="account-name" value={name} maxLength={200} placeholder="Their name" onInput={(event) => setName((event.target as HTMLInputElement).value)} />
                    <button type="submit" class="button button-primary" disabled={create.busy || name.trim() === ""}>
                        Make a patron
                    </button>
                </div>
                <p class="muted small">They get a patron key, shown once, to open the dashboard with.</p>
                <ErrorNote error={create.error} />
            </form>

            <Section title="All patrons" count={accounts.data?.length}>
                <ErrorNote error={accounts.error} />
                {accounts.data === null && accounts.error === null && <Loading />}
                <div class="list">
                    {(accounts.data ?? []).map((account) => (
                        <div key={account.id} class="row">
                            <div class="row-main">
                                <div class="row-title">{account.name}</div>
                                <div class="row-meta">
                                    <code title={account.id}>{shortId(account.id)}</code> · joined {ago(account.createdAt, now)}
                                </div>
                            </div>
                        </div>
                    ))}
                </div>
            </Section>
        </main>
    );
}
