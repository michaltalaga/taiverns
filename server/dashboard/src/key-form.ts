// What the form for a new key sends: the key's role, its name and, for a quest giver's, the tAIvern it posts to.

import type { CreateKeyRequest, Role } from "@taiverns/shared";

/** The kinds of key a user makes for themselves. Only an admin makes admin keys. */
export type OwnRole = Exclude<Role, "admin">;

export interface KeyForm {
    role: OwnRole;
    name: string;
    /** The tAIvern a quest giver key posts to, by id, or "" while none is chosen. Other keys post to none. */
    pool: string;
}

/** The request the form makes, or null while it lacks a name or, for a quest giver key, a tAIvern. */
export function keyRequest(form: KeyForm): CreateKeyRequest | null {
    const name = form.name.trim();
    if (name === "") return null;
    if (form.role !== "client") return { role: form.role, name };
    return form.pool === "" ? null : { role: form.role, name, pool: form.pool };
}
