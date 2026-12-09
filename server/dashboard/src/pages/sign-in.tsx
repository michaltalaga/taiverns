// Signing in, with an email and a password, which is one of the user's account keys; or, on a server no admin can sign
// in to yet, setting it up as its first admin (CONTEXT.md, decision 45).

import type { SetupResponse } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Copy, ErrorNote, Loading } from "../components/ui";
import { useAction, useLoad } from "../hooks";
import { session } from "../session";

export function SignIn({ refusal }: { refusal: string | null }) {
    const setup = useLoad(() => api.setupStatus(), []);
    return (
        <main class="sign-in">
            <div class="sign-in-card card">
                <Logo large />
                <p class="lead">One queue for every AI job: projects post quests, and peons on any machine with a GPU take them.</p>
                <ErrorNote error={setup.error} />
                {setup.data === null ? setup.error === null && <Loading /> : setup.data.open ? <SetUp /> : <SignInForm refusal={refusal} />}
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
