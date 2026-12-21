// The directory's storage, behind a small interface like the board's (board-store.ts): the directory's Durable Object
// keeps it in SQLite (sqlite-directory-store.ts), and a build on Node and PostgreSQL would implement the same interface.
// Instants are milliseconds since the epoch.

import type { AccountRole, Role, SignInProvider } from "@taiverns/shared";

export interface AccountRow {
    id: string;
    name: string;
    /** In lower case, one account's alone; null for an account made before users had emails. */
    email: string | null;
    role: AccountRole;
    createdAt: number;
    /** When the user was deleted; null while they aren't (CONTEXT.md, decision 44). */
    deletedAt: number | null;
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
    /** The provider whose sign-in made this account key; null for any other key. */
    signInProvider: SignInProvider | null;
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

/** A one-time link that gives a machine a worker key (CONTEXT.md, decision 38). */
export interface JoinLinkRow {
    id: string;
    poolId: string;
    /** The account the worker's key goes into. */
    accountId: string;
    /** The sha256 of the code, in hex. The code itself is never stored. */
    hash: string;
    createdAt: number;
    expiresAt: number;
    usedAt: number | null;
    machine: string | null;
    keyId: string | null;
}

/** A machine waiting for a user to approve it, by the code it shows (CONTEXT.md, decision 38). */
export interface PairingRow {
    id: string;
    /** The sha256 of the code, as entered without its dash, in hex. */
    codeHash: string;
    /** The sha256 of the secret the machine asks with, in hex. */
    secretHash: string;
    machine: string;
    /** The address the machine asked from, which limits how many pairings wait from one place; null when unknown. */
    address: string | null;
    /** Its address and a place, as shown to whoever approves it. */
    from: string | null;
    createdAt: number;
    expiresAt: number;
    /** Set when approved: who approved it, and for which pools. The key is made when the machine next asks. */
    approvedAt: number | null;
    accountId: string | null;
    poolIds: string[] | null;
    /** The worker key whose place it was approved to take, which gets a new secret when the machine next asks; null for a new key. */
    replacesKeyId: string | null;
}

/** A user signing in with a provider (CONTEXT.md, decision 67): from the browser's way there to the key it ends with. */
export interface SignInRow {
    /** The sha256 of the state the provider sends the browser back with, in hex. */
    stateHash: string;
    /** The sha256 of the verifier, the browser's own secret, in hex: only the browser that began the sign-in ends it. */
    verifierHash: string;
    provider: SignInProvider;
    redirectUri: string;
    expiresAt: number;
    /** Set once the provider vouched for an email of this user's. */
    accountId: string | null;
    /** Set once the sign-in failed: why. */
    error: string | null;
}

export interface DirectoryStore {
    insertAccount(account: AccountRow): Promise<void>;
    updateAccount(account: AccountRow): Promise<void>;
    getAccount(id: string): Promise<AccountRow | null>;
    getAccountByEmail(email: string): Promise<AccountRow | null>;
    listAccounts(): Promise<AccountRow[]>;

    insertKey(key: KeyRow): Promise<void>;
    /** Changes its name, its hash (a new secret, in place of the old) and when it was revoked. */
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

    /** A worker key joins a pool (CONTEXT.md, decision 60). Joining twice changes nothing. */
    joinPool(keyId: string, poolId: string, joinedAt: number): Promise<void>;
    /** A worker key leaves a pool; says whether it had joined it. */
    leavePool(keyId: string, poolId: string): Promise<boolean>;
    /** The pools a worker key has joined, open or not, in the order it joined them. */
    listWorkerPools(keyId: string): Promise<string[]>;
    /** The worker keys that have joined a pool. */
    listPoolWorkers(poolId: string): Promise<string[]>;
    /** The account's worker keys leave the pool, as when the account does; returns those that had joined it. */
    leavePoolForAccount(poolId: string, accountId: string): Promise<string[]>;

    insertJoinLink(link: JoinLinkRow): Promise<void>;
    getJoinLink(id: string): Promise<JoinLinkRow | null>;
    getJoinLinkByHash(hash: string): Promise<JoinLinkRow | null>;
    listJoinLinks(poolId: string): Promise<JoinLinkRow[]>;
    /** Marks a link used, unless it already was; says whether it marked it. */
    useJoinLink(id: string, usedAt: number, machine: string, keyId: string): Promise<boolean>;
    deleteJoinLink(id: string): Promise<void>;
    /** Deletes the links that expired unused before `expiredBefore`, and those used before `usedBefore`. */
    deleteOldJoinLinks(expiredBefore: number, usedBefore: number): Promise<void>;

    insertPairing(pairing: PairingRow): Promise<void>;
    getPairing(id: string): Promise<PairingRow | null>;
    getPairingByCode(codeHash: string): Promise<PairingRow | null>;
    /** Records an approval, unless the pairing already has one; says whether it recorded it. */
    approvePairing(id: string, approvedAt: number, accountId: string, poolIds: string[], replacesKeyId: string | null): Promise<boolean>;
    /** Deletes a pairing; says whether there was one to delete. */
    deletePairing(id: string): Promise<boolean>;
    deleteExpiredPairings(before: number): Promise<void>;
    /** How many pairings wait: from one address (null: from no known address), and in all. */
    countPairings(address: string | null): Promise<{ fromAddress: number; all: number }>;
    /** Adds a sign-in, in place of any begun before with the same verifier. */
    insertSignIn(signIn: SignInRow): Promise<void>;
    getSignIn(stateHash: string): Promise<SignInRow | null>;
    getSignInByVerifier(verifierHash: string): Promise<SignInRow | null>;
    /** Records how the sign-in went, unless it already has; says whether it recorded it. */
    endSignIn(stateHash: string, accountId: string | null, error: string | null): Promise<boolean>;
    /** Deletes a sign-in; says whether there was one to delete. */
    deleteSignIn(stateHash: string): Promise<boolean>;
    deleteExpiredSignIns(before: number): Promise<void>;
}
