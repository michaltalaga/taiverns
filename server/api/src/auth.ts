// Who is calling, and what their key may do.

import type { Role } from "@taiverns/shared";
import { BoardError } from "./errors";

/** A key's account and role. */
export interface Principal {
    role: Role;
    accountId: string;
    keyId: string;
    /** Whether the key does what an admin does: whether it is the account key of a user whose role is admin. */
    admin: boolean;
    /** Whether the key's account owns the pool it calls: set when the directory authorizes a call to a pool. */
    ownsPool?: boolean;
}

/** The header in which the Cloudflare Worker hands a pool's Durable Object the principal it checked. Only the Cloudflare Worker reaches the Durable Objects, and it overwrites any such header a caller sends. */
export const principalHeader = "Taiverns-Principal";

/** The secret from `Authorization: Bearer <secret>`. */
export function bearer(request: Request): string | null {
    const header = request.headers.get("Authorization");
    const match = header === null ? null : /^Bearer\s+(\S+)$/i.exec(header);
    return match?.[1] ?? null;
}

/** Refuses a key of any role but these. */
export function allow(principal: Principal, ...roles: Role[]): Principal {
    if (!roles.includes(principal.role)) throw new BoardError("forbidden", `This call is for ${roles.join(" or ")} keys, not ${principal.role} keys.`);
    return principal;
}

/** Refuses anyone but an admin, with their own account key. */
export function allowAdmin(principal: Principal): Principal {
    if (!principal.admin) throw new BoardError("forbidden", "This call is for admins.");
    return principal;
}
