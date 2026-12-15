// Signing in, with an email and a password, which is one of the user's account keys, or with Google, Microsoft or GitHub;
// or, on a server no admin can sign in to yet, setting it up as its first admin (CONTEXT.md, decisions 45 and 67).

import { type SetupResponse, type SignInProvider, signInProviderNames } from "@taiverns/shared";
import { useEffect, useState } from "preact/hooks";
import { api } from "../api";
import { ProviderIcon } from "../components/provider-icons";
import { Copy, ErrorNote, Loading } from "../components/ui";
import { useAction, useLoad } from "../hooks";
import { REPOSITORY } from "../peon-links";
import { session } from "../session";
import { newVerifier, PendingSignIn, type SignInReturn, signInReturn } from "../sign-in-providers";

export function SignIn({ refusal }: { refusal: string | null }) {
    const setup = useLoad(() => api.setupStatus(), []);
    return (
        <main class="sign-in">
            <div class="sign-in-card card">
                <Logo large />
                <p class="lead">One queue for every AI job: projects post quests, and peons on any machine with a GPU take them.</p>
                <ErrorNote error={setup.error} />
                {setup.data === null ? setup.error === null && <Loading /> : setup.data.open ? <SetUp /> : <SignInForm refusal={refusal} />}
                <a class="source-link" href={REPOSITORY} target="_blank" rel="noreferrer">
                    <ProviderIcon provider="github" />
                    tAIverns on GitHub
                </a>
            </div>
        </main>
    );
}

function SignInForm({ refusal }: { refusal: string | null }) {
    const [email, setEmail] = useState("");
    const [password, setPassword] = useState("");
    const signIn = useAction(async () => {
        await api.signIn(email.trim(), password.trim());
        session.signInWithKey(password);
    });
    return (
        <>
            <form
                onSubmit={(event) => {
                    event.preventDefault();
                    void signIn.run();
                }}
            >
                <label for="email">Email</label>
                <input id="email" type="email" autoComplete="username" value={email} onInput={(event) => setEmail((event.target as HTMLInputElement).value)} />
                <label for="password">Password</label>
                <input id="password" type="password" autoComplete="current-password" value={password} onInput={(event) => setPassword((event.target as HTMLInputElement).value)} />
                {refusal !== null && signIn.error === null && (
                    <p class="error-note" role="alert">
                        {refusal}
                    </p>
                )}
                <ErrorNote error={signIn.error} />
                <button type="submit" class="button button-primary" disabled={signIn.busy || email.trim() === "" || password.trim() === ""}>
                    Sign in
                </button>
            </form>
            <ProviderSignIn />
            <details class="help">
                <summary>Where do I get a password?</summary>
                <p>
                    Your password is an <strong>account key</strong>, which starts <code>taiverns_</code>: the one an admin gave you with your user, or the one the server showed when you set it up. You can make yourself a new one on your Keys page, and revoke the old.
                </p>
                <p>This browser keeps it until you sign out.</p>
            </details>
        </>
    );
}

const pending = new PendingSignIn(window.sessionStorage);

/** What the server said when it sent the browser back from a provider, read once, and taken out of the address. */
function takeSignInReturn(): SignInReturn | null {
    const back = signInReturn(window.location.search);
    if (back !== null) window.history.replaceState(null, "", `${window.location.pathname}${window.location.hash}`);
    return back;
}

/**
 * Signing in with a provider the server offers: the browser goes there with a verifier this tab keeps, and comes back
 * here, where the verifier takes the account key the sign-in ended with. The key is this browser's own, which it
 * revokes as it signs out.
 */
function ProviderSignIn() {
    const options = useLoad(() => api.signInOptions(), []);
    const [back] = useState<SignInReturn | null>(takeSignInReturn);
    const begin = useAction(async (provider: SignInProvider) => {
        const verifier = newVerifier();
        pending.begin(provider, verifier);
        window.location.assign((await api.beginSignIn(provider, verifier)).url);
    });
    const end = useAction(async (provider: SignInProvider) => {
        const verifier = pending.take(provider);
        if (verifier === null) throw new Error(`This tab didn't begin that sign-in with ${signInProviderNames[provider]}: sign in again here.`);
        const signedIn = await api.signInKey(provider, verifier);
        session.signInWithKey(signedIn.key.secret, { accountId: signedIn.key.accountId, keyId: signedIn.key.id });
    });
    useEffect(() => {
        if (back !== null && "provider" in back) void end.run(back.provider);
    }, []);
    // Back from a provider, the key is taken at once: until then, or until it is refused, there is nothing to press.
    if (back !== null && "provider" in back && end.error === null) return <Loading label={`Signing you in with ${signInProviderNames[back.provider]}…`} />;
    const providers = options.data?.providers ?? [];
    return (
        <>
            {back !== null && "error" in back && (
                <p class="error-note" role="alert">
                    {back.error}
                </p>
            )}
            <ErrorNote error={end.error} />
            {providers.length > 0 && (
                <div class="sign-in-providers">
                    <p class="sign-in-or">or</p>
                    {providers.map((provider) => (
                        <button key={provider} type="button" class="button" disabled={begin.busy} onClick={() => void begin.run(provider)}>
                            Sign in with {signInProviderNames[provider]}
                        </button>
                    ))}
                    <p class="muted small">With an account there whose email is your user's here.</p>
                    <ErrorNote error={begin.error} />
                </div>
            )}
        </>
    );
}

/** Setting the server up: whoever does it first is its first admin, and gets their password, shown once. */
function SetUp() {
    const [name, setName] = useState("");
    const [email, setEmail] = useState("");
    const [made, setMade] = useState<SetupResponse | null>(null);
    const setUp = useAction(async () => setMade(await api.setup(name.trim(), email.trim())));
    if (made !== null) {
        // A form with the email and the password, so that the browser offers to keep them as it signs in.
        return (
            <form
                onSubmit={(event) => {
                    event.preventDefault();
                    session.signInWithKey(made.key.secret);
                }}
            >
                <h2>You are this server's admin</h2>
                <p>This is your password. It is shown this once: let your browser or password manager keep it with your email.</p>
                <input type="email" autoComplete="username" value={made.account.email ?? ""} readOnly aria-label="Email" />
                <input type="text" autoComplete="new-password" value={made.key.secret} readOnly aria-label="Password" onFocus={(event) => (event.target as HTMLInputElement).select()} />
                <Copy text={made.key.secret} label="Copy the password" />
                <button type="submit" class="button button-primary">
                    I've kept it: sign in
                </button>
            </form>
        );
    }
    return (
        <form
            onSubmit={(event) => {
                event.preventDefault();
                void setUp.run();
            }}
        >
            <h2>Set this server up</h2>
            <p class="muted small">No admin can sign in to it yet. Whoever sets it up first is its admin, who makes the other users.</p>
            <label for="setup-name">Your name</label>
            <input id="setup-name" value={name} maxLength={200} autoComplete="name" onInput={(event) => setName((event.target as HTMLInputElement).value)} />
            <label for="setup-email">Your email</label>
            <input id="setup-email" type="email" autoComplete="username" value={email} onInput={(event) => setEmail((event.target as HTMLInputElement).value)} />
            <ErrorNote error={setUp.error} />
            <button type="submit" class="button button-primary" disabled={setUp.busy || name.trim() === "" || email.trim() === ""}>
                Set it up
            </button>
        </form>
    );
}

export function Logo({ large = false }: { large?: boolean }) {
    return (
        <span class={large ? "logo logo-large" : "logo"}>
            <img src="/favicon.svg" alt="" width={large ? 40 : 26} height={large ? 40 : 26} />
            <span>
                t<b>AI</b>verns
            </span>
        </span>
    );
}
