// Signing in with Google, Microsoft or GitHub (CONTEXT.md, decision 67): what each is called, the verifier this tab keeps
// while the browser is at the provider, which only it can end the sign-in with, and what the server says when it sends
// the browser back here, before the page's # address.

import type { SignInProvider } from "@taiverns/shared";
import { signInProviders } from "@taiverns/shared";

export const signInLabels: Record<SignInProvider, string> = { google: "Google", microsoft: "Microsoft", github: "GitHub" };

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
