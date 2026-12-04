// The directory: accounts and their keys, the pools (tAIverns) and who belongs to which (CONTEXT.md, decision 22).
// Every call that reaches a pool is first authorized here. Like the board, it knows nothing of Cloudflare.

import type { Account, CreatedKey, CreateKeyRequest, CreatePoolRequest, ErrorCode, Key, Me, Member, Pool } from "@taiverns/shared";
import { accountOf, allow, type Principal } from "./auth";
import type { Clock } from "./board";
import type { AccountRow, DirectoryStore, KeyRow, PoolRow } from "./directory-store";
import { BoardError } from "./errors";
import { newSecret, sameSecret, sha256Hex } from "./secrets";

/** Reaches the pools' boards, to drop the connections of workers that may no longer serve them. */
export interface PoolBoards {
    closeWorkers(poolId: string, workerIds: string[], reason: string): Promise<void>;
}

export interface DirectorySettings {
    /** The admin key, from the Cloudflare Worker's secret ADMIN_KEY; null when none is set. */
    adminKey: string | null;
}

export type Authorization = { principal: Principal; refusal: null } | { principal: null; refusal: { code: ErrorCode; message: string } };

export class Directory {
    constructor(private readonly store: DirectoryStore, private readonly clock: Clock, private readonly boards: PoolBoards, private readonly settings: DirectorySettings) {}

    async authenticate(secret: string | null): Promise<Principal | null> {
        if (secret === null) return null;
        if (this.settings.adminKey !== null && (await sameSecret(secret, this.settings.adminKey))) return { role: "admin", accountId: null, keyId: null };
        const key = await this.store.getKeyByHash(await sha256Hex(secret));
        if (key === null || key.revokedAt !== null) return null;
        return { role: key.role, accountId: key.accountId, keyId: key.id };
    }

    /**
     * Whether a key may reach a pool's jobs, files and workers' connections: an admin's always; others' when their
     * account belongs to the pool, and a client key's only in the pool it posts to. A pool the caller doesn't belong to
     * is not found, so that nobody learns which pools exist.
     */
    async authorize(secret: string | null, poolId: string): Promise<Authorization> {
        const principal = await this.authenticate(secret);
        if (principal === null) return refuse("unauthorized", "Send a key the server knows as Authorization: Bearer <key>.");
        const pool = await this.store.getPool(poolId);
        const notFound = refuse("notFound", `There is no pool ${poolId} that this key's account belongs to.`);
        if (pool === null) return notFound;
        if (principal.role === "admin") return { principal, refusal: null };
        if (principal.accountId === null || (await this.store.getMember(poolId, principal.accountId)) === null) return notFound;
        if (principal.role === "client" && (await this.store.getKey(principal.keyId!))?.poolId !== poolId) return refuse("forbidden", "This client key posts to another pool.");
        return { principal: { ...principal, ownsPool: principal.accountId === pool.ownerAccountId }, refusal: null };
    }

    /** Whether a pool exists, for a call that carries no key (an upload link's), so that it touches no pool's board for a made-up pool. */
    async poolExists(poolId: string): Promise<boolean> {
        return (await this.store.getPool(poolId)) !== null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Accounts and keys

    /** Who a key is: its role, its account, and the pools the account belongs to. */
    async me(principal: Principal): Promise<Me> {
        if (principal.accountId === null || principal.keyId === null) return { role: principal.role, account: null, key: null, pools: [] };
        const account = await this.store.getAccount(principal.accountId);
        const key = await this.store.getKey(principal.keyId);
        if (account === null || key === null) throw new Error(`The key ${principal.keyId} or its account is gone.`);
        return { role: principal.role, account: accountView(account), key: keyView(key), pools: (await this.store.listMemberships(account.id)).map((membership) => membership.poolId) };
    }

    async createAccount(principal: Principal, name: string): Promise<Account> {
        allow(principal, "admin");
        const account: AccountRow = { id: crypto.randomUUID(), name, createdAt: this.clock.now() };
        await this.store.insertAccount(account);
        return accountView(account);
    }

    async listAccounts(principal: Principal): Promise<Account[]> {
        allow(principal, "admin");
        return (await this.store.listAccounts()).map(accountView);
    }

    /** An admin makes any key; an account key makes its own account's keys, but no admin key. A client key posts to one pool, which its account must belong to. */
    async createKey(principal: Principal, accountId: string, request: CreateKeyRequest): Promise<CreatedKey> {
        await this.actFor(principal, accountId);
        if (principal.role !== "admin" && request.role === "admin") throw new BoardError("forbidden", "Only an admin makes admin keys.");
        if (request.role === "client" && request.pool === undefined) throw new BoardError("invalid", "pool must be given for a client key: the pool it posts to.");
        if (request.role !== "client" && request.pool !== undefined) throw new BoardError("invalid", "pool is only for client keys.");
        if (request.pool !== undefined && (await this.store.getMember(request.pool, accountId)) === null) throw new BoardError("notFound", `Account ${accountId} doesn't belong to a pool ${request.pool}.`);
        const secret = newSecret("taiverns_");
        const key: KeyRow = { id: crypto.randomUUID(), accountId, role: request.role, name: request.name, poolId: request.pool ?? null, hash: await sha256Hex(secret), createdAt: this.clock.now(), revokedAt: null };
        await this.store.insertKey(key);
        return { ...keyView(key), secret };
    }

    async listKeys(principal: Principal, accountId: string): Promise<Key[]> {
        await this.actFor(principal, accountId);
        return (await this.store.listKeys(accountId)).map(keyView);
    }

    /** Revokes a key. A worker key's connections to its pools are closed. */
    async revokeKey(principal: Principal, accountId: string, keyId: string): Promise<Key> {
        await this.actFor(principal, accountId);
        const key = await this.store.getKey(keyId);
        if (key === null || key.accountId !== accountId) throw new BoardError("notFound", `Account ${accountId} has no key ${keyId}.`);
        if (key.revokedAt !== null) return keyView(key);
        const revoked = { ...key, revokedAt: this.clock.now() };
        await this.store.updateKey(revoked);
        if (key.role === "worker") for (const membership of await this.store.listMemberships(accountId)) await this.boards.closeWorkers(membership.poolId, [key.id], "The worker's key was revoked.");
        return keyView(revoked);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Pools and members

    /** Opens a pool, private unless asked otherwise. An account key opens one for its own account; an admin names the owner. The owner is its first member. */
    async createPool(principal: Principal, request: CreatePoolRequest): Promise<Pool> {
        allow(principal, "account", "admin");
        const ownerAccountId = principal.role === "admin" ? request.ownerAccountId : accountOf(principal).accountId;
        if (ownerAccountId === undefined) throw new BoardError("invalid", "ownerAccountId must be given when an admin opens a pool.");
        if (principal.role !== "admin" && request.ownerAccountId !== undefined && request.ownerAccountId !== ownerAccountId) throw new BoardError("forbidden", "An account key opens pools for its own account.");
        if ((await this.store.getAccount(ownerAccountId)) === null) throw new BoardError("notFound", `There is no account ${ownerAccountId}.`);
        const now = this.clock.now();
        const pool: PoolRow = { id: crypto.randomUUID(), name: request.name, ownerAccountId, public: request.public ?? false, createdAt: now };
        await this.store.insertPool(pool);
        await this.store.insertMember({ poolId: pool.id, accountId: ownerAccountId, joinedAt: now });
        return poolView(pool);
    }

    /** All pools for an admin; for anyone else, the pools their account belongs to and the public ones. */
    async listPools(principal: Principal): Promise<Pool[]> {
        return (await this.store.listPools(principal.role === "admin" ? null : principal.accountId)).map(poolView);
    }

    async getPool(principal: Principal, poolId: string): Promise<Pool> {
        const pool = await this.store.getPool(poolId);
        if (pool === null || !(pool.public || (await this.isMember(principal, pool)))) throw new BoardError("notFound", `There is no pool ${poolId} that this key's account belongs to.`);
        return poolView(pool);
    }

    async listMembers(principal: Principal, poolId: string): Promise<Member[]> {
        const pool = await this.memberPool(principal, poolId);
        return this.members(pool.id);
    }

    /**
     * The keys that act in a pool, without their secrets, so that its members can put names to the ids on its board:
     * the client keys that post to it, and its members' worker keys. Revoked ones too, since the board remembers them.
     */
    async listPoolKeys(principal: Principal, poolId: string): Promise<Key[]> {
        const pool = await this.memberPool(principal, poolId);
        const keys: KeyRow[] = [];
        for (const member of await this.store.listMembers(pool.id)) keys.push(...(await this.store.listKeys(member.accountId)).filter((key) => key.role === "worker" || (key.role === "client" && key.poolId === pool.id)));
        return keys.sort((a, b) => a.createdAt - b.createdAt || a.id.localeCompare(b.id)).map(keyView);
    }

    /** The pool's owner (with an account key) or an admin adds an account to a pool. Adding a member twice changes nothing. */
    async addMember(principal: Principal, poolId: string, accountId: string): Promise<Member[]> {
        const pool = await this.ownedPool(principal, poolId);
        if ((await this.store.getAccount(accountId)) === null) throw new BoardError("notFound", `There is no account ${accountId}.`);
        await this.store.insertMember({ poolId: pool.id, accountId, joinedAt: this.clock.now() });
        return this.members(pool.id);
    }

    /** The pool's owner or an admin removes a member, whose workers' connections to the pool are closed. The owner stays. */
    async removeMember(principal: Principal, poolId: string, accountId: string): Promise<Member[]> {
        const pool = await this.ownedPool(principal, poolId);
        if (accountId === pool.ownerAccountId) throw new BoardError("conflict", "The pool's owner can't be removed from it.");
        await this.store.deleteMember(pool.id, accountId);
        const workers = (await this.store.listKeys(accountId)).filter((key) => key.role === "worker").map((key) => key.id);
        if (workers.length > 0) await this.boards.closeWorkers(pool.id, workers, "The worker's account left the pool.");
        return this.members(pool.id);
    }

    /** An account key joins a public pool. */
    async join(principal: Principal, poolId: string): Promise<Member[]> {
        const { accountId } = accountOf(allow(principal, "account"));
        const pool = await this.store.getPool(poolId);
        if (pool === null || !(pool.public || (await this.isMember(principal, pool)))) throw new BoardError("notFound", `There is no public pool ${poolId}.`);
        await this.store.insertMember({ poolId: pool.id, accountId, joinedAt: this.clock.now() });
        return this.members(pool.id);
    }

    // -----------------------------------------------------------------------------------------------------------------

    private async members(poolId: string): Promise<Member[]> {
        const members: Member[] = [];
        for (const member of await this.store.listMembers(poolId)) {
            const account = await this.store.getAccount(member.accountId);
            members.push({ accountId: member.accountId, name: account?.name ?? "", joinedAt: instant(member.joinedAt) });
        }
        return members;
    }

    /** Refuses anyone but an admin or the account's own account key. */
    private async actFor(principal: Principal, accountId: string): Promise<void> {
        allow(principal, "account", "admin");
        if (principal.role !== "admin" && principal.accountId !== accountId) throw new BoardError("forbidden", "An account key acts only for its own account.");
        if ((await this.store.getAccount(accountId)) === null) throw new BoardError("notFound", `There is no account ${accountId}.`);
    }

    private async isMember(principal: Principal, pool: PoolRow): Promise<boolean> {
        if (principal.role === "admin") return true;
        return principal.accountId !== null && (await this.store.getMember(pool.id, principal.accountId)) !== null;
    }

    private async memberPool(principal: Principal, poolId: string): Promise<PoolRow> {
        const pool = await this.store.getPool(poolId);
        if (pool === null || !(await this.isMember(principal, pool))) throw new BoardError("notFound", `There is no pool ${poolId} that this key's account belongs to.`);
        return pool;
    }

    private async ownedPool(principal: Principal, poolId: string): Promise<PoolRow> {
        allow(principal, "account", "admin");
        const pool = await this.memberPool(principal, poolId);
        if (principal.role !== "admin" && principal.accountId !== pool.ownerAccountId) throw new BoardError("forbidden", "Only the pool's owner manages its members.");
        return pool;
    }
}

function refuse(code: ErrorCode, message: string): Authorization {
    return { principal: null, refusal: { code, message } };
}

function instant(milliseconds: number): string {
    return new Date(milliseconds).toISOString();
}

function accountView(account: AccountRow): Account {
    return { id: account.id, name: account.name, createdAt: instant(account.createdAt) };
}

function keyView(key: KeyRow): Key {
    return { id: key.id, accountId: key.accountId, role: key.role, name: key.name, pool: key.poolId, createdAt: instant(key.createdAt), revokedAt: key.revokedAt === null ? null : instant(key.revokedAt) };
}

function poolView(pool: PoolRow): Pool {
    return { id: pool.id, name: pool.name, ownerAccountId: pool.ownerAccountId, public: pool.public, createdAt: instant(pool.createdAt) };
}
