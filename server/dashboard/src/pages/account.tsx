// The user's own page: what the server keeps about them, which the privacy page (public/privacy.html) tells all users;
// how they sign in, by their email with a password or with a provider that vouches for it (CONTEXT.md, decision 67);
// the tAIverns they are in, and their peons and quest givers. Their name and email are changed here, and their account deleted.

import { type Account, type Key, type Pool, type Role, type SignInProvider, signInProviderNames } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { ProviderIcon } from "../components/provider-icons";
import { Chip, Day, ErrorNote, Fact, Facts, IdLine, Loading, PageHeader, Section } from "../components/ui";
import { useMe } from "../context";
import { ago } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { href } from "../router";
import { session } from "../session";
import { lastSignIns } from "../sign-in-providers";
import { accountRoles } from "../words";

/** The keys the page lists, each kind in a section of its own: the user's account keys are how they sign in, above. */
const kinds: { role: Role; title: string }[] = [
    { role: "worker", title: "Your peons" },
    { role: "client", title: "Your quest givers" },
];

export function AccountPage({ onAccountChanged }: { onAccountChanged: () => Promise<void> }) {
    const me = useMe();
    const now = useNow();
    const account = me.account;
    const keys = useLoad(() => api.keys(account.id), [account.id]);
    const pools = useLoad(() => api.pools(), [me.pools.join(",")]);
    const offered = useLoad(() => api.signInOptions(), []);

    const mine = (pools.data ?? []).filter((pool) => me.pools.includes(pool.id));
    const poolNames = new Map((pools.data ?? []).map((pool) => [pool.id, pool.name]));
    return (
        <main class="page">
            <PageHeader title="Your account">
                <p class="lead">
                    What this server keeps about you, and how you sign in. <a href="/privacy">What it does with it</a>.
                </p>
            </PageHeader>

            <Section title="You">
                <Facts>
                    <Fact label="Role">{accountRoles[account.role].label}</Fact>
                    <Fact label="Added">
                        <Day instant={account.createdAt} />
                    </Fact>
                </Facts>
                <p class="muted small">{accountRoles[account.role].meaning}</p>
                <AccountDetails account={account} onChanged={onAccountChanged} />
                <IdLine label="Account id" id={account.id} />
                <p class="muted small">Give it to a tAIvern's owner, so that they can add you to it.</p>
            </Section>

            <Section title="Signing in">
                <ErrorNote error={keys.error ?? offered.error} />
                {(keys.data === null || offered.data === null) && keys.error === null && offered.error === null && <Loading />}
                {account.email === null && <p class="muted">You have no email yet, so you can't sign in: give yourself one above.</p>}
                {account.email !== null && keys.data !== null && offered.data !== null && <SignInWays keys={keys.data} providers={offered.data.providers} current={me.key.signedInWith} now={now} />}
            </Section>

            <Section title="Your tAIverns" count={mine.length}>
                <ErrorNote error={pools.error} />
                {pools.data === null && pools.error === null && <Loading />}
                {pools.data !== null && mine.length === 0 && <p class="muted">None yet: open one, or ask a tAIvern's owner to add you.</p>}
                <div class="list">
                    {mine.map((pool) => <TaivernRow key={pool.id} pool={pool} owned={pool.ownerAccountId === account.id} />)}
                </div>
            </Section>

            {kinds.map((kind) => {
                const ofKind = (keys.data ?? []).filter((key) => key.role === kind.role && key.revokedAt === null);
                return (
                    <Section
                        key={kind.role}
                        title={kind.title}
                        count={keys.data === null ? undefined : ofKind.length}
                        actions={
                            <a class="button button-small" href={href({ page: "keys" })}>
                                Manage
                            </a>
                        }
                    >
                        <ErrorNote error={keys.error} />
                        {keys.data !== null && ofKind.length === 0 && <p class="muted">None yet.</p>}
                        <div class="list">
                            {ofKind.map((key) => <KeyLine key={key.id} keyRow={key} poolNames={poolNames} now={now} />)}
                        </div>
                    </Section>
                );
            })}

            {me.role === "account" && <DeleteAccount account={account} owned={mine.filter((pool) => pool.ownerAccountId === account.id)} />}
        </main>
    );
}

/**
 * The ways the user signs in: their email and a password, and each provider the server offers, with when they last
 * signed in with it. Nothing links a provider's account to the user (CONTEXT.md, decision 67), so a provider is never
 * shown as theirs, only as used.
 */
function SignInWays({ keys, providers, current, now }: { keys: readonly Key[]; providers: readonly SignInProvider[]; current: SignInProvider | null; now: number }) {
    const last = lastSignIns(keys);
    return (
        <div class="list">
            <div class="row">
                <div class="row-main">
                    <div class="row-title">
                        Email and password
                        {current === null && <Chip tone="good">This dashboard</Chip>}
                    </div>
                </div>
            </div>
            {providers.map((provider) => {
                const lastSignIn = last[provider];
                return (
                    <div key={provider} class="row">
                        <div class="row-main">
                            <div class="row-title">
                                <ProviderIcon provider={provider} />
                                {signInProviderNames[provider]}
                                {current === provider && <Chip tone="good">This dashboard</Chip>}
                            </div>
                        </div>
                        <div class="row-side muted small">{lastSignIn === null ? "never" : ago(lastSignIn, now)}</div>
                    </div>
                );
            })}
        </div>
    );
}

/** A peon key or a quest giver key of the user's, not revoked: what it is called, the tAIverns it is for, and when it was made. */
function KeyLine({ keyRow, poolNames, now }: { keyRow: Key; poolNames: ReadonlyMap<string, string>; now: number }) {
    const name = (id: string) => poolNames.get(id) ?? "a tAIvern you left";
    const serves = keyRow.pools ?? [];
    const reach = keyRow.role === "client" ? (keyRow.pool === null ? null : `posts to ${name(keyRow.pool)}`) : serves.length === 0 ? "serves no tAIvern yet" : `serves ${serves.map(name).join(", ")}`;
    return (
        <div class="row">
            <div class="row-main">
                <div class="row-title">{keyRow.name}</div>
                <div class="row-meta">
                    {reach !== null && <>{reach} · </>}
                    made {ago(keyRow.createdAt, now)}
                </div>
            </div>
        </div>
    );
}

function TaivernRow({ pool, owned }: { pool: Pool; owned: boolean }) {
    return (
        <a class="row" href={href({ page: "pool", poolId: pool.id, tab: "board" })}>
            <div class="row-main">
                <div class="row-title">
                    {pool.name}
                    {owned && <Chip tone="good">Owner</Chip>}
                    {pool.public && <Chip tone="quiet">Public</Chip>}
                </div>
            </div>
        </a>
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
