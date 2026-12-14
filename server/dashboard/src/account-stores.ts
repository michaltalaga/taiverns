// A tAIvern's store in an account its owner signs in to, OneDrive or Google Drive (CONTEXT.md, decision 62): what each
// is, and what the server says when it sends the browser back here from the sign-in, before the page's # address.

import type { AccountStoreKind } from "@taiverns/shared";

export const accountStores: Record<AccountStoreKind, { label: string; signIn: string; meaning: string }> = {
    onedrive: { label: "OneDrive", signIn: "Sign in with Microsoft", meaning: "A folder of this tAIvern's own in your OneDrive, under Apps. You sign in: nothing to paste." },
    googleDrive: { label: "Google Drive", signIn: "Sign in with Google", meaning: "A folder of this tAIvern's own in your Google Drive, under tAIverns. You sign in: nothing to paste." },
};

/** How a sign-in ended, as the server said: connected, or why not. */
export type StoreOutcome = { connected: true } | { connected: false; message: string };

/** What the server said in the address's query, `?store=connected` or `?storeError=…`; null when it said nothing. */
export function storeOutcome(search: string): StoreOutcome | null {
    const query = new URLSearchParams(search);
    if (query.get("store") === "connected") return { connected: true };
    const error = query.get("storeError");
    return error === null ? null : { connected: false, message: error };
}
