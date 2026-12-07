// Join links and pairing, as the dashboard shows them: how a machine gets a peon key of its own, with no key copied to
// it (CONTEXT.md, decision 38).

import type { JoinLink } from "@taiverns/shared";

/** A join link: the server's address, with the code after the #, so that a browser that opens it never sends the code to the server. */
export function joinLink(origin: string, code: string): string {
    return `${origin}/#/join/${encodeURIComponent(code)}`;
}

/** What to run on the machine that joins with a link. */
export function joinCommand(link: string): string {
    return `taiverns worker join ${link}`;
}

/** What to run on a machine to pair it: with no key, the peon asks the server for a pairing and shows its code. */
export function pairCommand(origin: string): string {
    return `taiverns worker --server ${origin}`;
}

export type JoinLinkState = "unused" | "used" | "expired";

/** Whether a join link still works, was used by a machine, or expired unused. */
export function joinLinkState(link: JoinLink, now: number): JoinLinkState {
    if (link.usedAt !== null) return "used";
    return Date.parse(link.expiresAt) <= now ? "expired" : "unused";
}
