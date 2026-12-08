// What every page shares: who is signed in, and the names that go with the ids on a tAIvern's board.

import type { Key, Me, Member } from "@taiverns/shared";
import { createContext } from "preact";
import { useContext, useMemo } from "preact/hooks";
import { api } from "./api";
import { shortId } from "./format";
import { useLoad } from "./hooks";

export const MeContext = createContext<Me | null>(null);

/** Who is signed in. The app shows no page until it knows. */
export function useMe(): Me {
    const me = useContext(MeContext);
    if (me === null) throw new Error("useMe is for pages shown once the user is known.");
    return me;
}

/** Whether the signed-in key reaches a tAIvern's board: an admin reaches all, a user those they belong to. */
export function reaches(me: Me, poolId: string): boolean {
    return me.role === "admin" || me.pools.includes(poolId);
}

export interface PoolNames {
    members: Member[];
    keys: Key[];
    /** A member's name, by their account's id. */
    account(accountId: string): string;
    /** A peon's or quest giver's name, by its key's id. */
    key(keyId: string): string;
    keyById(keyId: string): Key | null;
    isMember(accountId: string): boolean;
    refresh(): Promise<void>;
}

/** The names of a tAIvern's members, peons and quest givers, refreshed now and then. */
export function usePoolNames(poolId: string): PoolNames {
    const members = useLoad(() => api.members(poolId), [poolId], 30_000);
    const keys = useLoad(() => api.poolKeys(poolId), [poolId], 30_000);
    return useMemo(() => {
        const memberList = members.data ?? [];
        const keyList = keys.data ?? [];
        const memberNames = new Map(memberList.map((member) => [member.accountId, member.name]));
        const byId = new Map(keyList.map((key) => [key.id, key]));
        return {
            members: memberList,
            keys: keyList,
            account: (accountId) => memberNames.get(accountId) ?? `a former member (${shortId(accountId)})`,
            key: (keyId) => byId.get(keyId)?.name ?? `a key no longer here (${shortId(keyId)})`,
            keyById: (keyId) => byId.get(keyId) ?? null,
            isMember: (accountId) => memberNames.has(accountId),
            refresh: async () => {
                await Promise.all([members.refresh(), keys.refresh()]);
            },
        };
    }, [members.data, keys.data]);
}
