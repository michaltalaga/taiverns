// What the form for a new tAIvern sends: its name, whether anyone may join and, when an admin opens it, the user who
// owns it. An admin's key belongs to no account, so a tAIvern an admin opens is some user's from the start.

import type { CreatePoolRequest, Role } from "@taiverns/shared";

export interface PoolForm {
    name: string;
    public: boolean;
    /** The user who owns it, by account id, or "" while none is chosen. Only an admin chooses: a user's tAIvern is their own. */
    owner: string;
}

/** The request the form makes for a key of this role, or null while it lacks a name or, for an admin, an owner. */
export function poolRequest(form: PoolForm, opener: Role): CreatePoolRequest | null {
    const name = form.name.trim();
    if (name === "") return null;
    if (opener !== "admin") return { name, public: form.public };
    return form.owner === "" ? null : { name, public: form.public, ownerAccountId: form.owner };
}
