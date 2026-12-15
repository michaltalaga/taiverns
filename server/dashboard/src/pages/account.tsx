// The user's own page: what the server keeps about them, which the privacy page (public/privacy.html) tells all users;
// how they sign in, by their email with a password or with a provider that vouches for it (CONTEXT.md, decision 67);
// the tAIverns they are in and how many keys they have. Their name and email are changed here, and their account deleted.

import { type Account, type Key, type Pool, type Role, type SignInProvider, signInProviderNames } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Chip, Day, ErrorNote, Fact, Facts, IdLine, Loading, PageHeader, Section } from "../components/ui";
import { useMe } from "../context";
import { ago } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { href } from "../router";
import { session } from "../session";
import { lastSignIns } from "../sign-in-providers";
import { accountRoles, roles } from "../words";

const kinds: Role[] = ["worker", "client", "account"];

export function AccountPage({ onAccountChanged }: { onAccountChanged: () => Promise<void> }) {
    const me = useMe();
    const now = useNow();
    const account = me.account;
    const keys = useLoad(() => api.keys(account.id), [account.id]);
    const pools = useLoad(() => api.pools(), [me.pools.join(",")]);
    const offered = useLoad(() => api.signInOptions(), []);

    const mine = (pools.data ?? []).filter((pool) => me.pools.includes(pool.id));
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
                {keys.data !== null && offered.data !== null && <SignInWays email={account.email} keys={keys.data} providers={offered.data.providers} current={me.key.signedInWith} now={now} />}
            </Section>

            <Section title="Your tAIverns" count={mine.length}>
                <ErrorNote error={pools.error} />
                {pools.data === null && pools.error === null && <Loading />}
                {pools.data !== null && mine.length === 0 && <p class="muted">None yet: open one, or ask a tAIvern's owner to add you.</p>}
                <div class="list">
                    {mine.map((pool) => <TaivernRow key={pool.id} pool={pool} owned={pool.ownerAccountId === account.id} />)}
                </div>
            </Section>

            <Section title="Your keys">
                <ErrorNote error={keys.error} />
                {keys.data !== null && (
                    <Facts>
                        {kinds.map((role) => (
                            <Fact key={role} label={roles[role].plural}>
                                {keys.data!.filter((key) => key.role === role && key.revokedAt === null).length}
                            </Fact>
                        ))}
                    </Facts>
                )}
                <p class="muted small">
                    Not counting those revoked. <a href={href({ page: "keys" })}>Make and revoke them on your keys</a>.
                </p>
            </Section>

            {me.role === "account" && <DeleteAccount account={account} owned={mine.filter((pool) => pool.ownerAccountId === account.id)} />}
        </main>
    );
}

/**
 * The ways the user signs in: their email with one of their account keys as the password, and each provider the server
 * offers, with any account there whose verified email is theirs. Nothing links a provider's account to the user: the
 * email is what counts, so the page says when they last used each, not that one is theirs.
 */
function SignInWays({ email, keys, providers, current, now }: { email: string | null; keys: readonly Key[]; providers: readonly SignInProvider[]; current: SignInProvider | null; now: number }) {
    if (email === null) return <p class="muted">You have no email yet, so you can't sign in: give yourself one above.</p>;
    const passwords = keys.filter((key) => key.role === "account" && key.signedInWith === null && key.revokedAt === null).length;
    const last = lastSignIns(keys);
    return (
        <>
            <div class="list">
                <div class="row">
                    <div class="row-main">
                        <div class="row-title">
                            Email and password
                            {current === null && <Chip tone="good">This dashboard</Chip>}
                        </div>
                        <div class="row-meta">
                            {email}, with {passwordWords(passwords)} as the password
                        </div>
                    </div>
                </div>
                {providers.map((provider) => {
                    const lastSignIn = last[provider];
                    return (
                        <div key={provider} class="row">
                            <div class="row-main">
                                <div class="row-title">
                                    {signInProviderNames[provider]}
                                    {current === provider && <Chip tone="good">This dashboard</Chip>}
                                </div>
                                <div class="row-meta">
                                    any {signInProviderNames[provider]} account whose verified email is {email} · {lastSignIn === null ? "not used yet" : `last signed in ${ago(lastSignIn, now)}`}
                                </div>
                            </div>
                        </div>
                    );
                })}
            </div>
            <p class="muted small">
                {providers.length === 0 ? "This server offers no provider to sign in with." : "No account at a provider is linked to you: the email is what counts. Signing out revokes the key a provider's sign-in gave that browser."}
            </p>
        </>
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

/** The account keys the user made themselves, which they sign in with as a password, in words. */
function passwordWords(count: number): string {
    if (count === 0) return "an account key, which you make on your keys";
    return count === 1 ? "your account key" : `one of your ${count} account keys`;
}
