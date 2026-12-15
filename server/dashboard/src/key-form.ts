// What the form for a new key sends: the key's role, its name and, for a quest giver's, the tAIvern it posts to, or for a
// peon's, the tAIverns it joins. And what a new quest giver key is given to its project as: its connection string, which
// the clients read.

import { type CreatedKey, type CreateKeyRequest, connectionString, type Role } from "@taiverns/shared";

/** A client a project posts quests with: where it runs, its package, and what adds the package to a project. */
export interface Client {
    readonly platform: string;
    readonly name: string;
    readonly install: string;
}

export const CLIENTS: readonly Client[] = [
    { platform: ".NET", name: "Taiverns.Client", install: "dotnet add package Taiverns.Client" },
    { platform: "Node", name: "@taiverns/client", install: "npm install @taiverns/client" },
];

export interface KeyForm {
    role: Role;
    name: string;
    /** The tAIvern a quest giver key posts to, by id, or "" while none is chosen. Other keys post to none. */
    pool: string;
    /** The tAIverns a peon key joins, by id, which its peon serves (CONTEXT.md, decision 60): none is fine, as it joins others later. Other keys join none. */
    pools: string[];
}

/** The request the form makes, or null while it lacks a name or, for a quest giver key, a tAIvern. */
export function keyRequest(form: KeyForm): CreateKeyRequest | null {
    const name = form.name.trim();
    if (name === "") return null;
    if (form.role === "worker") return { role: form.role, name, pools: [...new Set(form.pools)] };
    if (form.role !== "client") return { role: form.role, name };
    return form.pool === "" ? null : { role: form.role, name, pool: form.pool };
}

/**
 * The connection string a project posts with, for a new quest giver key: the server, by the dashboard's own origin, the
 * tAIvern the key posts to, and the key (CONTEXT.md, decision 47). The clients read it from one environment variable.
 * Null for any other key.
 */
export function questGiverConnection(origin: string, key: CreatedKey): string | null {
    return key.role === "client" && key.pool !== null ? connectionString(origin, key.pool, key.secret) : null;
}
