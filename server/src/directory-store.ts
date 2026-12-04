// The directory's storage, behind a small interface like the board's (board-store.ts): the directory's Durable Object
// keeps it in SQLite (sqlite-directory-store.ts), and a build on Node and PostgreSQL would implement the same interface.
// Instants are milliseconds since the epoch.

import type { Role } from "@taiverns/shared";

export interface AccountRow {
    id: string;
    name: string;
    createdAt: number;
}

export interface KeyRow {
    id: string;
    accountId: string;
    role: Role;
    name: string;
    /** The pool a client key posts to; null for other roles. */
    poolId: string | null;
    /** The sha256 of the secret, in hex. The secret itself is never stored. */
    hash: string;
    createdAt: number;
    revokedAt: number | null;
}

export interface PoolRow {
    id: string;
    name: string;
    ownerAccountId: string;
    public: boolean;
    createdAt: number;
}

export interface MemberRow {
    poolId: string;
    accountId: string;
    joinedAt: number;
}

export interface DirectoryStore {
    insertAccount(account: AccountRow): Promise<void>;
    getAccount(id: string): Promise<AccountRow | null>;
    listAccounts(): Promise<AccountRow[]>;

    insertKey(key: KeyRow): Promise<void>;
    updateKey(key: KeyRow): Promise<void>;
    getKey(id: string): Promise<KeyRow | null>;
    getKeyByHash(hash: string): Promise<KeyRow | null>;
    listKeys(accountId: string): Promise<KeyRow[]>;

    insertPool(pool: PoolRow): Promise<void>;
    getPool(id: string): Promise<PoolRow | null>;
    /** All pools; or, given an account, the pools it belongs to and the public ones. */
    listPools(visibleTo: string | null): Promise<PoolRow[]>;

    insertMember(member: MemberRow): Promise<void>;
    deleteMember(poolId: string, accountId: string): Promise<void>;
    getMember(poolId: string, accountId: string): Promise<MemberRow | null>;
    listMembers(poolId: string): Promise<MemberRow[]>;
    /** The pools an account belongs to. */
    listMemberships(accountId: string): Promise<MemberRow[]>;
}
