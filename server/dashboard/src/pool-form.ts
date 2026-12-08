// What the form for a new tAIvern sends: its name, whether anyone may join and, when an admin opens it for another
// user, that user. The admin key belongs to no user, so a tAIvern it opens is always another's.

import type { CreatePoolRequest } from "@taiverns/shared";

export interface PoolForm {
    name: string;
    public: boolean;
    /** The user who owns it, by account id, or "" while none is chosen. A user's tAIvern is their own; only an admin chooses another. */
    owner: string;
}

/** The request the form makes for whoever opens it (their account's id; null for the admin key), or null while it lacks a name or an owner. */
export function poolRequest(form: PoolForm, own: string | null): CreatePoolRequest | null {
    const name = form.name.trim();
    if (name === "" || form.owner === "") return null;
    return form.owner === own ? { name, public: form.public } : { name, public: form.public, ownerAccountId: form.owner };
}
