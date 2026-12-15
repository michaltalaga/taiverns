// Signing in with a provider: what the server says as it sends the browser back, and the verifier this tab keeps.

import { signInProviders, verifierMinLength } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { newVerifier, PendingSignIn, signInReturn } from "../src/sign-in-providers";

/** A tab's session storage, in memory. */
function storage(): Pick<Storage, "getItem" | "setItem" | "removeItem"> {
    const items = new Map<string, string>();
    return { getItem: (key) => items.get(key) ?? null, setItem: (key, value) => void items.set(key, value), removeItem: (key) => void items.delete(key) };
}

describe("a sign-in with a provider", () => {
    it("is read back from the address's query, before the page's # address", () => {
        const message = "The sign-in is unknown: sign in again.";
        for (const provider of signInProviders) expect(signInReturn(`?signIn=${provider}`)).toEqual({ provider });
        expect(signInReturn(`?${new URLSearchParams({ signInError: message })}`)).toEqual({ error: message });
        expect(signInReturn("?signIn=myspace")).toBeNull();
        expect(signInReturn("")).toBeNull();
        expect(signInReturn("?store=connected")).toBeNull();
    });

    it("ends with the verifier the tab began it with, once, and only for the provider it began it with", () => {
        const pending = new PendingSignIn(storage());
        const verifier = newVerifier();
        pending.begin("github", verifier);
        expect(pending.take("github")).toBe(verifier);
        expect(pending.take("github")).toBeNull();
        pending.begin("google", verifier);
        expect(pending.take("microsoft")).toBeNull();
        expect(pending.take("google")).toBeNull();
    });

    it("makes a new verifier each time, long enough for the server", () => {
        const verifiers = new Set(Array.from({ length: 20 }, () => newVerifier()));
        expect(verifiers.size).toBe(20);
        for (const verifier of verifiers) expect(verifier.length).toBeGreaterThanOrEqual(verifierMinLength);
    });
});
