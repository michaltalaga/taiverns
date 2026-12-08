// Until users sign in with an account (DESIGN.md, open questions), the dashboard opens with a user's account key.

import { useState } from "preact/hooks";
import { session } from "../session";

export function SignIn({ refusal }: { refusal: string | null }) {
    const [key, setKey] = useState("");
    const submit = (event: Event) => {
        event.preventDefault();
        if (key.trim() !== "") session.signInWithKey(key);
    };
    return (
        <main class="sign-in">
            <div class="sign-in-card card">
                <Logo large />
                <p class="lead">One queue for every AI job: projects post quests, and peons on any machine with a GPU take them.</p>
                <form onSubmit={submit}>
                    <label for="key">Your account key</label>
                    <input id="key" type="password" autoComplete="current-password" placeholder="taiverns_…" value={key} onInput={(event) => setKey((event.target as HTMLInputElement).value)} />
                    {refusal !== null && (
                        <p class="error-note" role="alert">
                            {refusal}
                        </p>
                    )}
                    <button type="submit" class="button button-primary" disabled={key.trim() === ""}>
                        Open the dashboard
                    </button>
                </form>
                <details class="help">
                    <summary>Where do I get a key?</summary>
                    <p>
                        Signing in with an account is coming. Until then, the dashboard opens with your <strong>account key</strong>: the key of role <code>account</code> that your server's admin made for you. An admin opens it with theirs too. The first time, open it with the server's admin key, to make yourself a user, an admin.
                    </p>
                    <p>The key stays in this browser only. Sign out to forget it.</p>
                </details>
            </div>
        </main>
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
