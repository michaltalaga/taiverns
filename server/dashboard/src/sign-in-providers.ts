// Signing in with Google, Microsoft or GitHub (CONTEXT.md, decision 67): the verifier this tab keeps while the browser
// is at the provider, which only it can end the sign-in with, what the server says when it sends the browser back here,
// before the page's # address, and when the user last signed in with each.

import type { Instant, Key, SignInProvider } from "@taiverns/shared";
import { signInProviders } from "@taiverns/shared";

/** When the user last signed in with each provider: the newest of their keys its sign-in made, revoked since or not; null for a provider they never signed in with. */
export function lastSignIns(keys: readonly Key[]): Record<SignInProvider, Instant | null> {
    const last = Object.fromEntries(signInProviders.map((provider) => [provider, null])) as Record<SignInProvider, Instant | null>;
    for (const key of keys) {
        const provider = key.signedInWith;
        if (provider === null) continue;
        const before = last[provider];
        if (before === null || Date.parse(key.createdAt) > Date.parse(before)) last[provider] = key.createdAt;
    }
    return last;
}

/** What the server said as it sent the browser back: which provider it was back from, or why it knew no such sign-in. */
export type SignInReturn = { provider: SignInProvider } | { error: string };

/** What the server said in the address's query, `?signIn={provider}` or `?signInError=…`; null when it said nothing. */
export function signInReturn(search: string): SignInReturn | null {
    const query = new URLSearchParams(search);
    const provider = query.get("signIn");
    if (provider !== null && (signInProviders as readonly string[]).includes(provider)) return { provider: provider as SignInProvider };
    const error = query.get("signInError");
    return error === null ? null : { error };
}

/** A new verifier: 32 random bytes, in base64url. */
export function newVerifier(): string {
    const bytes = crypto.getRandomValues(new Uint8Array(32));
    return btoa(String.fromCharCode(...bytes)).replaceAll("+", "-").replaceAll("/", "_").replaceAll("=", "");
}

const storageKey = "taiverns.signIn";

/** The sign-in this tab began, kept in its session storage, which the provider never sees, while the browser is there. */
export class PendingSignIn {
    constructor(private readonly storage: Pick<Storage, "getItem" | "setItem" | "removeItem">) {}

    begin(provider: SignInProvider, verifier: string): void {
        this.storage.setItem(storageKey, JSON.stringify({ provider, verifier }));
    }

    /** The verifier this tab began a sign-in with `provider` with, once; null when it began none. */
    take(provider: SignInProvider): string | null {
        const kept = this.storage.getItem(storageKey);
        this.storage.removeItem(storageKey);
        if (kept === null) return null;
        try {
            const pending = JSON.parse(kept) as { provider?: unknown; verifier?: unknown };
            return pending.provider === provider && typeof pending.verifier === "string" ? pending.verifier : null;
        } catch {
            return null;
        }
    }
}
