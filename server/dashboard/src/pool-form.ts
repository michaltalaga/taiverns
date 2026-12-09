// What the form for a new tAIvern sends: its name, whether anyone may join and, when an admin opens it for another
// user, that user.

import type { CreatePoolRequest } from "@taiverns/shared";

export interface PoolForm {
    name: string;
    public: boolean;
    /** The user who owns it, by account id: whoever opens it, unless an admin chooses another. */
    owner: string;
}

/** The request the form makes for whoever opens it (their account's id), or null while it lacks a name. */
export function poolRequest(form: PoolForm, own: string): CreatePoolRequest | null {
    const name = form.name.trim();
    if (name === "") return null;
    return form.owner === own ? { name, public: form.public } : { name, public: form.public, ownerAccountId: form.owner };
}
