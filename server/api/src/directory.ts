// The directory: accounts and their keys, the pools (tAIverns) and who belongs to which (CONTEXT.md, decision 22).
// Every call that reaches a pool is first authorized here. Like the board, it knows nothing of Cloudflare.

import type { Account, ApprovePairingRequest, CreateAccountRequest, CreatedJoinLink, CreatedKey, CreateKeyRequest, CreatePoolRequest, ErrorCode, FindPairingRequest, JoinLink, Key, Me, Member, NewPairing, Pairing, PairingRequest, PairingStatus, Pool, Role, SetAccountRoleRequest, SetupRequest, SetupResponse, SetupStatus, SignedIn, SignInProvider, SignInRequest, UpdateAccountRequest, UseJoinLinkRequest, WorkerKey } from "@taiverns/shared";
import { joinLinkSeconds, pairingSeconds, signInKeyName } from "@taiverns/shared";
import { allow, allowAdmin, type Principal } from "./auth";
import type { Clock } from "./board";
import type { AccountRow, DirectoryStore, JoinLinkRow, KeyRow, PairingRow, PoolRow, SignInRow } from "./directory-store";
import { BoardError } from "./errors";
import { newSecret, sha256Hex } from "./secrets";

/** Reaches the pools' boards, to drop the connections of keys that may no longer act in them, workers' and quest givers', to tell a worker which pools it serves, and to move one worker's runs to another. */
export interface PoolBoards {
    closeConnections(poolId: string, keyIds: string[], reason: string): Promise<void>;
    /** The pools the worker key serves now, for its connection to the pool's board, which it leaves if the pool isn't among them (CONTEXT.md, decision 60). */
    workerPools(poolId: string, keyId: string, pools: string[]): Promise<void>;
    /** What the worker of one key ran in the pool goes to the worker of another. */
    moveRuns(poolId: string, fromKeyId: string, toKeyId: string): Promise<void>;
}

export type Authorization = { principal: Principal; refusal: null } | { principal: null; refusal: { code: ErrorCode; message: string } };

export class Directory {
    constructor(private readonly store: DirectoryStore, private readonly clock: Clock, private readonly boards: PoolBoards) {}

    /** Who a key is. A user's admin role goes with their account key alone: their quest givers and peons are a user's. */
    async authenticate(secret: string | null): Promise<Principal | null> {
        if (secret === null) return null;
        const key = await this.store.getKeyByHash(await sha256Hex(secret));
        if (key === null || key.revokedAt !== null) return null;
        const account = await this.store.getAccount(key.accountId);
        if (account === null || account.deletedAt !== null) return null;
        return { role: key.role, accountId: key.accountId, keyId: key.id, admin: key.role === "account" && account.role === "admin" };
    }

    /**
     * Whether a key may reach a pool's jobs, files and workers' connections: an admin's always; others' when their
     * account belongs to the pool, a client key's only in the pool it posts to, and a worker key's only in the pools it
     * has joined (CONTEXT.md, decision 60). A pool the caller doesn't belong to is not found, so that nobody learns which
     * pools exist; nor is a closed one, whose owner was deleted.
     */
    async authorize(secret: string | null, poolId: string): Promise<Authorization> {
        const principal = await this.authenticate(secret);
        if (principal === null) return refuse("unauthorized", "Send a key the server knows as Authorization: Bearer <key>.");
        const pool = await this.store.getPool(poolId);
        const notFound = refuse("notFound", `There is no pool ${poolId} that this key's account belongs to.`);
        if (pool === null) return notFound;
        if (principal.admin) return { principal: { ...principal, ownsPool: principal.accountId === pool.ownerAccountId }, refusal: null };
        if (await this.closed(pool)) return notFound;
        if ((await this.store.getMember(poolId, principal.accountId)) === null) return notFound;
        if (principal.role === "client" && (await this.store.getKey(principal.keyId))?.poolId !== poolId) return refuse("forbidden", "This client key posts to another pool.");
        if (principal.role === "worker" && !(await this.store.listWorkerPools(principal.keyId)).includes(poolId)) return refuse("notFound", `This peon key hasn't joined pool ${poolId}: its user adds it on the pool's Peons tab.`);
        return { principal: { ...principal, ownsPool: principal.accountId === pool.ownerAccountId }, refusal: null };
    }

    /** Whether a pool exists, for a call that carries no key (an upload link's), so that it touches no pool's board for a made-up pool. */
    async poolExists(poolId: string): Promise<boolean> {
        return (await this.store.getPool(poolId)) !== null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Accounts and keys

    /**
     * Who a key is: its role, whether it does what an admin does, its account, and the open pools the account belongs to;
     * for a worker key, those it has joined, which its worker serves and learns here (CONTEXT.md, decision 60).
     */
    async me(principal: Principal): Promise<Me> {
        const account = await this.store.getAccount(principal.accountId);
        const key = await this.store.getKey(principal.keyId);
        if (account === null || key === null) throw new Error(`The key ${principal.keyId} or its account is gone.`);
        const view = await this.keyView(key);
        const pools: string[] = [];
        if (view.pools !== null) pools.push(...view.pools);
        else for (const membership of await this.store.listMemberships(account.id)) if (await this.inOpenPool(membership.poolId, account.id)) pools.push(membership.poolId);
        return { role: principal.role, admin: principal.admin, account: accountView(account), key: view, pools };
    }

    /** Whether the server waits for its first admin: while no admin can sign in, whoever sets it up first is one (CONTEXT.md, decision 45). */
    async setupStatus(): Promise<SetupStatus> {
        return { open: !(await this.adminCanSignIn()) };
    }

    /** Makes the first admin, with their first account key, which is their password; refused once an admin can sign in. */
    async setup(request: SetupRequest): Promise<SetupResponse> {
        if (await this.adminCanSignIn()) throw new BoardError("conflict", "The server is set up already: sign in, or ask an admin to make you a user.");
        await this.freeEmail(request.email, null);
        const account: AccountRow = { id: crypto.randomUUID(), name: request.name, email: request.email, role: "admin", createdAt: this.clock.now(), deletedAt: null };
        await this.store.insertAccount(account);
        return { account: accountView(account), key: await this.newKey(account.id, "account", "Password", null, []) };
    }

    /** Signs a user in: their email, and one of their account keys as the password. */
    async signIn(request: SignInRequest): Promise<Me> {
        const account = await this.store.getAccountByEmail(request.email);
        const principal = await this.authenticate(request.password);
        if (account === null || principal === null || principal.role !== "account" || principal.accountId !== account.id) throw new BoardError("unauthorized", "The email or the password is wrong.");
        return this.me(principal);
    }

    /**
     * Begins a user's sign-in with a provider, for ten minutes (CONTEXT.md, decision 67): the state the provider sends the
     * browser back with. `verifier` is the browser's own secret, which only it holds, and which it ends the sign-in with.
     */
    async beginSignIn(provider: SignInProvider, verifier: string, redirectUri: string): Promise<{ state: string; expiresAt: number }> {
        const now = this.clock.now();
        await this.store.deleteExpiredSignIns(now);
        const state = newSecret("signin_");
        const expiresAt = now + signInMs;
        await this.store.insertSignIn({ stateHash: await sha256Hex(state), verifierHash: await sha256Hex(verifier), provider, redirectUri, expiresAt, accountId: null, error: null });
        return { state, expiresAt };
    }

    /** The sign-in the state the provider sent the browser back with is for; null when it is unknown or expired. */
    async signInFor(state: string): Promise<SignInRow | null> {
        const signIn = await this.store.getSignIn(await sha256Hex(state));
        return signIn === null || signIn.expiresAt <= this.clock.now() ? null : signIn;
    }

    /**
     * The provider vouched for the emails of the account signed in to, its main one first, or it failed: the sign-in is
     * for the user who has one of those emails, and isn't deleted. Only an email the provider verified counts, so that
     * nobody signs in as a user by giving an account of theirs that user's email. A sign-in that ended stays as it ended.
     */
    async endSignIn(signIn: SignInRow, outcome: { emails: string[] } | { error: string }): Promise<void> {
        if ("error" in outcome) {
            await this.store.endSignIn(signIn.stateHash, null, outcome.error);
            return;
        }
        const accounts: AccountRow[] = [];
        for (const email of outcome.emails) {
            const account = await this.store.getAccountByEmail(email);
            if (account !== null) accounts.push(account);
        }
        const account = accounts.find((each) => each.deletedAt === null) ?? null;
        let error: string | null = null;
        if (outcome.emails.length === 0) error = "That account has no email its provider verified: verify one there, or sign in another way.";
        else if (account === null && accounts.length > 0) error = "Your user was deleted: an admin restores them.";
        else if (account === null) error = `No user here has the email ${outcome.emails.join(" or ")}: an admin makes you one, with your email.`;
        await this.store.endSignIn(signIn.stateHash, account?.id ?? null, error);
    }

    /**
     * Ends a sign-in, once, for the browser that began it, with its verifier: a new account key of the user's, named for
     * the provider and marked as its, which the browser calls with until it signs out and revokes it.
     */
    async signInKey(provider: SignInProvider, verifier: string): Promise<SignedIn> {
        const signIn = await this.store.getSignInByVerifier(await sha256Hex(verifier));
        const unknown = new BoardError("unauthorized", "This browser began no such sign-in, or it is more than ten minutes old: sign in again.");
        if (signIn === null || signIn.provider !== provider || signIn.expiresAt <= this.clock.now()) throw unknown;
        if (signIn.accountId === null && signIn.error === null) throw new BoardError("conflict", "The provider hasn't sent the browser back yet.");
        if (!(await this.store.deleteSignIn(signIn.stateHash))) throw unknown;
        if (signIn.error !== null) throw new BoardError("unauthorized", signIn.error);
        const account = await this.store.getAccount(signIn.accountId!);
        if (account === null || account.deletedAt !== null) throw new BoardError("unauthorized", "Your user was deleted: an admin restores them.");
        const key = await this.newKey(account.id, "account", signInKeyName(provider), null, [], provider);
        return { key, me: await this.me({ role: "account", accountId: account.id, keyId: key.id, admin: account.role === "admin" }) };
    }

    async createAccount(principal: Principal, request: CreateAccountRequest): Promise<Account> {
        allowAdmin(principal);
        await this.freeEmail(request.email, null);
        const account: AccountRow = { id: crypto.randomUUID(), name: request.name, email: request.email, role: request.role ?? "user", createdAt: this.clock.now(), deletedAt: null };
        await this.store.insertAccount(account);
        return accountView(account);
    }

    /** An admin, or the user with their account key, changes the user's name or email. */
    async updateAccount(principal: Principal, accountId: string, request: UpdateAccountRequest): Promise<Account> {
        const account = await this.actFor(principal, accountId);
        if (request.email !== undefined) await this.freeEmail(request.email, accountId);
        const changed = { ...account, name: request.name ?? account.name, email: request.email ?? account.email };
        await this.store.updateAccount(changed);
        return accountView(changed);
    }

    /** Every account, deleted ones too, so that an admin can restore them. */
    async listAccounts(principal: Principal): Promise<Account[]> {
        allowAdmin(principal);
        return (await this.store.listAccounts()).map(accountView);
    }

    /** An admin makes a user an admin, or an admin a user again; their account key gains or loses an admin's reach at its next call. */
    async setAccountRole(principal: Principal, accountId: string, request: SetAccountRoleRequest): Promise<Account> {
        allowAdmin(principal);
        const account = await this.store.getAccount(accountId);
        if (account === null) throw new BoardError("notFound", `There is no account ${accountId}.`);
        if (account.role === "admin" && request.role !== "admin") await this.keepAnAdmin(accountId, null);
        const changed = { ...account, role: request.role };
        await this.store.updateAccount(changed);
        return accountView(changed);
    }

    /**
     * Deletes a user, by an admin or with the user's own account key (CONTEXT.md, decision 44). Nothing is erased: the
     * user's keys stop working, and the pools they own close to all but admins, until an admin restores them. Their
     * workers' and quest givers' connections are closed, and so is every connection to the pools they own.
     */
    async deleteAccount(principal: Principal, accountId: string): Promise<Account> {
        const account = await this.actFor(principal, accountId);
        if (account.deletedAt !== null) return accountView(account);
        if (account.role === "admin") await this.keepAnAdmin(accountId, null);
        const deleted = { ...account, deletedAt: this.clock.now() };
        await this.store.updateAccount(deleted);
        for (const membership of await this.store.listMemberships(accountId)) {
            const owned = (await this.store.getPool(membership.poolId))?.ownerAccountId === accountId;
            const leaving = owned ? (await this.store.listMembers(membership.poolId)).map((member) => member.accountId) : [accountId];
            const keys = await this.connectingKeys(membership.poolId, leaving);
            if (keys.length > 0) await this.boards.closeConnections(membership.poolId, keys, owned ? "The pool's owner was deleted." : "The key's account was deleted.");
        }
        return accountView(deleted);
    }

    /**
     * An admin restores a deleted user: their keys work again, but for those revoked, and the pools they own open again.
     * The workers that joined those pools hear that they serve them again.
     */
    async restoreAccount(principal: Principal, accountId: string): Promise<Account> {
        allowAdmin(principal);
        const account = await this.store.getAccount(accountId);
        if (account === null) throw new BoardError("notFound", `There is no account ${accountId}.`);
        if (account.deletedAt === null) return accountView(account);
        const restored = { ...account, deletedAt: null };
        await this.store.updateAccount(restored);
        const told = new Set<string>();
        for (const pool of await this.store.listPools(null)) {
            if (pool.ownerAccountId !== accountId) continue;
            for (const keyId of await this.store.listPoolWorkers(pool.id)) {
                const key = await this.store.getKey(keyId);
                if (key === null || told.has(key.id)) continue;
                told.add(key.id);
                await this.tellWorker(key, []);
            }
        }
        return accountView(restored);
    }

    /**
     * An admin makes any account's keys; an account key makes its own account's. A client key posts to one pool, which its
     * account must belong to. A worker key joins the pools given, among those its account belongs to, or none.
     */
    async createKey(principal: Principal, accountId: string, request: CreateKeyRequest): Promise<CreatedKey> {
        const account = await this.actFor(principal, accountId);
        if (account.deletedAt !== null) throw new BoardError("conflict", `${account.name} was deleted as a user: restore them first.`);
        if (request.role === "client" && request.pool === undefined) throw new BoardError("invalid", "pool must be given for a client key: the pool it posts to.");
        if (request.role !== "client" && request.pool !== undefined) throw new BoardError("invalid", "pool is only for client keys.");
        if (request.role !== "worker" && request.pools !== undefined) throw new BoardError("invalid", "pools is only for worker keys.");
        for (const poolId of [...(request.pool === undefined ? [] : [request.pool]), ...(request.pools ?? [])]) {
            if (!(await this.inOpenPool(poolId, accountId))) throw new BoardError("notFound", `Account ${accountId} doesn't belong to a pool ${poolId}.`);
        }
        return this.newKey(accountId, request.role, request.name, request.pool ?? null, request.pools ?? []);
    }

    async listKeys(principal: Principal, accountId: string): Promise<Key[]> {
        await this.actFor(principal, accountId);
        return Promise.all((await this.store.listKeys(accountId)).map((key) => this.keyView(key)));
    }

    /**
     * Revokes a key. A worker key's connections to its pools are closed, and a client key's to its pool. With `runsTo`,
     * another worker key of the account, what the revoked key's worker ran goes to that one's (CONTEXT.md, decision 83):
     * once its connections are closed, so that it holds no job, and for a key revoked before too, so that a move that
     * failed half way ends when it is asked for again.
     */
    async revokeKey(principal: Principal, accountId: string, keyId: string, runsTo: string | null = null): Promise<Key> {
        await this.actFor(principal, accountId);
        const key = await this.store.getKey(keyId);
        if (key === null || key.accountId !== accountId) throw new BoardError("notFound", `Account ${accountId} has no key ${keyId}.`);
        if (runsTo !== null) {
            if (key.role !== "worker") throw new BoardError("invalid", "Only a peon key has runs to move to another.");
            if (runsTo === key.id || (await this.replaceableKey(accountId, runsTo)) === null) throw new BoardError("notFound", `Account ${accountId} has no other peon key ${runsTo} to move the runs to.`);
        }
        const revoked = await this.endKey(key);
        if (runsTo !== null) await this.moveRuns(key, runsTo);
        return revoked;
    }

    /** A worker key's runs go to another's, in every pool their account belongs to: those it left hold runs of its too. */
    private async moveRuns(key: KeyRow, runsTo: string): Promise<void> {
        for (const { poolId } of await this.store.listMemberships(key.accountId)) await this.boards.moveRuns(poolId, key.id, runsTo);
    }

    /** Ends a key, unless it was revoked already, and closes its connections. */
    private async endKey(key: KeyRow): Promise<Key> {
        if (key.revokedAt !== null) return this.keyView(key);
        if (key.role === "account") await this.keepAnAdmin(key.accountId, key.id);
        const revoked = { ...key, revokedAt: this.clock.now() };
        await this.store.updateKey(revoked);
        if (key.role === "worker") { for (const poolId of await this.store.listWorkerPools(key.id)) await this.boards.closeConnections(poolId, [key.id], "The key was revoked."); }
        if (key.role === "client" && key.poolId !== null) await this.boards.closeConnections(key.poolId, [key.id], "The key was revoked.");
        return this.keyView(revoked);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Pools and members

    /**
     * Opens a pool, private unless asked otherwise. An account key opens one for its own account, an admin's too, unless
     * the admin names another owner. The owner is its first member.
     */
    async createPool(principal: Principal, request: CreatePoolRequest): Promise<Pool> {
        allow(principal, "account");
        const ownerAccountId = request.ownerAccountId ?? principal.accountId;
        if (!principal.admin && ownerAccountId !== principal.accountId) throw new BoardError("forbidden", "An account key opens pools for its own account.");
        const owner = await this.store.getAccount(ownerAccountId);
        if (owner === null) throw new BoardError("notFound", `There is no account ${ownerAccountId}.`);
        if (owner.deletedAt !== null) throw new BoardError("conflict", `${owner.name} was deleted as a user: restore them first.`);
        const now = this.clock.now();
        const pool: PoolRow = { id: crypto.randomUUID(), name: request.name, ownerAccountId, public: request.public ?? false, createdAt: now };
        await this.store.insertPool(pool);
        await this.store.insertMember({ poolId: pool.id, accountId: ownerAccountId, joinedAt: now });
        return poolView(pool);
    }

    /** All pools for an admin, closed ones too; for anyone else, the open pools their account belongs to and the public ones. */
    async listPools(principal: Principal): Promise<Pool[]> {
        const pools: Pool[] = [];
        for (const pool of await this.store.listPools(principal.admin ? null : principal.accountId)) if (await this.reaches(principal, pool)) pools.push(poolView(pool));
        return pools;
    }

    async getPool(principal: Principal, poolId: string): Promise<Pool> {
        const pool = await this.store.getPool(poolId);
        if (pool === null || !(await this.reaches(principal, pool)) || !(pool.public || (await this.isMember(principal, pool)))) throw new BoardError("notFound", `There is no pool ${poolId} that this key's account belongs to.`);
        return poolView(pool);
    }

    async listMembers(principal: Principal, poolId: string): Promise<Member[]> {
        const pool = await this.memberPool(principal, poolId);
        return this.members(pool.id);
    }

    /**
     * The keys that act in a pool, without their secrets, so that its members can put names to the ids on its board:
     * the client keys that post to it, and its members' worker keys, each with whether it has joined the pool (`pools`
     * this pool alone, or none). Revoked ones too, since the board remembers them.
     */
    async listPoolKeys(principal: Principal, poolId: string): Promise<Key[]> {
        const pool = await this.memberPool(principal, poolId);
        const keys: KeyRow[] = [];
        for (const member of await this.store.listMembers(pool.id)) keys.push(...(await this.store.listKeys(member.accountId)).filter((key) => key.role === "worker" || (key.role === "client" && key.poolId === pool.id)));
        const joined = new Set(await this.store.listPoolWorkers(pool.id));
        return keys.sort((a, b) => a.createdAt - b.createdAt || a.id.localeCompare(b.id)).map((key) => poolKeyView(key, pool.id, joined.has(key.id)));
    }

    /**
     * A worker key joins a pool its account belongs to (CONTEXT.md, decision 60), by its own user's account key or an
     * admin: its user chooses each machine for each pool. Its worker hears of it, and starts serving the pool. Joining
     * twice changes nothing. Answers the key as the pool's list of keys has it.
     */
    async joinPool(principal: Principal, poolId: string, keyId: string): Promise<Key> {
        allow(principal, "account");
        const key = await this.store.getKey(keyId);
        if (key === null || (!principal.admin && key.accountId !== principal.accountId)) throw new BoardError("notFound", `You have no key ${keyId}.`);
        if (key.role !== "worker") throw new BoardError("invalid", "Only a peon key joins a pool: a quest giver key posts to the pool it was made for.");
        if (key.revokedAt !== null) throw new BoardError("conflict", "The key was revoked.");
        if (await this.deleted(key.accountId)) throw new BoardError("conflict", "The key's user was deleted: an admin restores them first.");
        if (!(await this.inOpenPool(poolId, key.accountId))) throw new BoardError("notFound", `The key's account doesn't belong to a pool ${poolId}: the pool's owner adds its user first.`);
        const before = await this.store.listWorkerPools(key.id);
        if (!before.includes(poolId)) {
            await this.store.joinPool(key.id, poolId, this.clock.now());
            await this.tellWorker(key, before);
        }
        return poolKeyView(key, poolId, true);
    }

    /**
     * A worker key leaves a pool, by its own user's account key, the pool's owner or an admin. Its worker hears of it: its
     * job in the pool goes back on the board at once, and its connection to the pool is closed. Leaving a pool it hadn't
     * joined changes nothing. Answers the key as the pool's list of keys has it.
     */
    async leavePool(principal: Principal, poolId: string, keyId: string): Promise<Key> {
        allow(principal, "account");
        const key = await this.store.getKey(keyId);
        const pool = await this.store.getPool(poolId);
        const before = key === null ? [] : await this.store.listWorkerPools(key.id);
        const ownsPool = pool !== null && pool.ownerAccountId === principal.accountId && before.includes(pool.id);
        if (key === null || !(principal.admin || key.accountId === principal.accountId || ownsPool)) throw new BoardError("notFound", `There is no key ${keyId} in pool ${poolId} that you may remove.`);
        if (key.role !== "worker") throw new BoardError("invalid", "Only a peon key leaves a pool: revoke a quest giver key instead.");
        if (await this.store.leavePool(key.id, poolId)) await this.tellWorker(key, before);
        return poolKeyView(key, poolId, false);
    }

    /** The pool's owner (with an account key) or an admin adds an account to a pool. Adding a member twice changes nothing. */
    async addMember(principal: Principal, poolId: string, accountId: string): Promise<Member[]> {
        const pool = await this.ownedPool(principal, poolId);
        const account = await this.store.getAccount(accountId);
        if (account === null) throw new BoardError("notFound", `There is no account ${accountId}.`);
        if (account.deletedAt !== null) throw new BoardError("conflict", `${account.name} was deleted as a user: an admin restores them first.`);
        await this.store.insertMember({ poolId: pool.id, accountId, joinedAt: this.clock.now() });
        return this.members(pool.id);
    }

    /**
     * The pool's owner or an admin removes a member. Their worker keys leave the pool, and their workers hear of it, as
     * when each leaves it by itself; their quest givers' connections to the pool are closed. The owner stays.
     */
    async removeMember(principal: Principal, poolId: string, accountId: string): Promise<Member[]> {
        const pool = await this.ownedPool(principal, poolId);
        if (accountId === pool.ownerAccountId) throw new BoardError("conflict", "The pool's owner can't be removed from it.");
        await this.store.deleteMember(pool.id, accountId);
        for (const keyId of await this.store.leavePoolForAccount(pool.id, accountId)) {
            const key = await this.store.getKey(keyId);
            if (key !== null) await this.tellWorker(key, [...(await this.store.listWorkerPools(key.id)), pool.id]);
        }
        const clients = (await this.store.listKeys(accountId)).filter((key) => key.role === "client" && key.poolId === pool.id).map((key) => key.id);
        if (clients.length > 0) await this.boards.closeConnections(pool.id, clients, "The key's account left the pool.");
        return this.members(pool.id);
    }

    /** An account key joins a public pool. */
    async join(principal: Principal, poolId: string): Promise<Member[]> {
        const { accountId } = allow(principal, "account");
        const pool = await this.store.getPool(poolId);
        if (pool === null || !(await this.reaches(principal, pool)) || !(pool.public || (await this.isMember(principal, pool)))) throw new BoardError("notFound", `There is no public pool ${poolId}.`);
        await this.store.insertMember({ poolId: pool.id, accountId, joinedAt: this.clock.now() });
        return this.members(pool.id);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // A worker's machine gets a key of its own, so that no key is copied to it (CONTEXT.md, decision 38): from a
    // one-time join link its maker gives it, or by pairing, which a signed-in user approves. Either way the key is a
    // worker key like any other, revoked like any other.

    /** The pool's owner, or an admin, makes a join link. The worker's key goes into the owner's account. */
    async createJoinLink(principal: Principal, poolId: string): Promise<CreatedJoinLink> {
        const pool = await this.ownedPool(principal, poolId, "invites peons");
        const code = newSecret("");
        const now = this.clock.now();
        const link: JoinLinkRow = { id: crypto.randomUUID(), poolId: pool.id, accountId: pool.ownerAccountId, hash: await sha256Hex(code), createdAt: now, expiresAt: now + joinLinkSeconds * 1000, usedAt: null, machine: null, keyId: null };
        await this.store.insertJoinLink(link);
        return { ...joinLinkView(link), code };
    }

    /** The pool's join links that can still be used, and those used in the last day, newest first. */
    async listJoinLinks(principal: Principal, poolId: string): Promise<JoinLink[]> {
        const pool = await this.ownedPool(principal, poolId, "invites peons");
        const now = this.clock.now();
        await this.store.deleteOldJoinLinks(now, now - usedJoinLinksKeptMs);
        return (await this.store.listJoinLinks(pool.id)).map(joinLinkView);
    }

    /** Revokes a join link: unused, it can't be used any more. A used one only leaves the list; its key stays, revoked on its own. */
    async revokeJoinLink(principal: Principal, poolId: string, linkId: string): Promise<JoinLink> {
        const pool = await this.ownedPool(principal, poolId, "invites peons");
        const link = await this.store.getJoinLink(linkId);
        if (link === null || link.poolId !== pool.id) throw new BoardError("notFound", `Pool ${poolId} has no join link ${linkId}.`);
        await this.store.deleteJoinLink(link.id);
        return joinLinkView(link);
    }

    /** A machine trades a join link's code, once, for a worker key in the account of the link's maker. It needs no key. */
    async useJoinLink(request: UseJoinLinkRequest): Promise<WorkerKey> {
        const link = await this.store.getJoinLinkByHash(await sha256Hex(request.code));
        const gone = new BoardError("notFound", "This join link isn't known, or was used, revoked or expired: ask the tAIvern's owner for another.");
        if (link === null || link.usedAt !== null || link.expiresAt <= this.clock.now() || (await this.deleted(link.accountId))) throw gone;
        if (!(await this.inOpenPool(link.poolId, link.accountId))) throw gone;
        const { row, secret } = await this.newWorkerKey(link.accountId, request.machine);
        if (!(await this.store.useJoinLink(link.id, row.createdAt, request.machine, row.id))) throw gone;
        await this.store.insertKey(row);
        await this.store.joinPool(row.id, link.poolId, row.createdAt);
        return { key: { ...(await this.keyView(row)), secret }, pools: [link.poolId] };
    }

    /**
     * A machine asks to be paired, with no key: it gets a code to show its user and a secret to ask with. Only so many
     * wait at once, from one address and in all, since anyone can ask.
     */
    async startPairing(request: PairingRequest, seen: { address: string | null; from: string | null }): Promise<NewPairing> {
        const now = this.clock.now();
        await this.store.deleteExpiredPairings(now);
        const waiting = await this.store.countPairings(seen.address);
        if (waiting.fromAddress >= pairingsPerAddress || waiting.all >= pairingsInAll) throw new BoardError("tooMany", "Too many machines wait to be paired just now. Try again in a few minutes.");
        let code: string;
        let codeHash: string;
        do {
            code = newPairingCode();
            codeHash = await sha256Hex(code);
        } while ((await this.store.getPairingByCode(codeHash)) !== null);
        const secret = newSecret("pairing_");
        const pairing: PairingRow = { id: crypto.randomUUID(), codeHash, secretHash: await sha256Hex(secret), machine: request.machine, address: seen.address, from: seen.from, createdAt: now, expiresAt: now + pairingSeconds * 1000, approvedAt: null, accountId: null, poolIds: null, replacesKeyId: null };
        await this.store.insertPairing(pairing);
        return { id: pairing.id, code: shownCode(code), secret, expiresAt: instant(pairing.expiresAt) };
    }

    /**
     * The machine asks, with its secret, whether it was approved. Approved, it gets its key, given once, and the pairing
     * is gone: a new key, made now, or the key whose place it takes, with a new secret. A pairing whose approver was
     * deleted as a user since, or whose key to replace was revoked since, has expired.
     */
    async pairingStatus(pairingId: string, secret: string | null): Promise<PairingStatus> {
        const pairing = await this.store.getPairing(pairingId);
        const unknown = new BoardError("notFound", "There is no such pairing: it was never asked for, or its key was given already.");
        if (pairing === null || secret === null || (await sha256Hex(secret)) !== pairing.secretHash) throw unknown;
        if (pairing.approvedAt === null && pairing.expiresAt > this.clock.now()) return { state: "waiting", expiresAt: instant(pairing.expiresAt) };
        const replaced = pairing.replacesKeyId === null ? null : await this.replaceableKey(pairing.accountId!, pairing.replacesKeyId);
        if (pairing.approvedAt === null || (await this.deleted(pairing.accountId!)) || (pairing.replacesKeyId !== null && replaced === null)) {
            await this.store.deletePairing(pairing.id);
            return { state: "expired" };
        }
        if (!(await this.store.deletePairing(pairing.id))) throw unknown;
        return { state: "approved", ...(replaced === null ? await this.newPairedKey(pairing) : await this.renewWorkerKey(replaced)) };
    }

    /** A paired machine's new key, which joins the pools picked that the approver still belongs to. */
    private async newPairedKey(pairing: PairingRow): Promise<WorkerKey> {
        const { row, secret } = await this.newWorkerKey(pairing.accountId!, pairing.machine);
        await this.store.insertKey(row);
        const pools: string[] = [];
        for (const poolId of pairing.poolIds!) if (await this.inOpenPool(poolId, row.accountId)) pools.push(poolId);
        for (const poolId of pools) await this.store.joinPool(row.id, poolId, row.createdAt);
        return { key: { ...(await this.keyView(row)), secret }, pools };
    }

    /**
     * The key gets a new secret, for a paired machine that takes its place, and keeps its id, name and pools, and with
     * them its peon's history. The secret it had stops working: the peon that held it is closed out of its pools.
     */
    private async renewWorkerKey(key: KeyRow): Promise<WorkerKey> {
        const secret = newSecret("taiverns_");
        const renewed = { ...key, hash: await sha256Hex(secret) };
        await this.store.updateKey(renewed);
        for (const poolId of await this.store.listWorkerPools(key.id)) await this.boards.closeConnections(poolId, [key.id], "The peon's key was given to another machine.");
        const view = await this.keyView(renewed);
        return { key: { ...view, secret }, pools: view.pools ?? [] };
    }

    /** What a user sees of the machine that shows a code, before approving it. */
    async findPairing(principal: Principal, request: FindPairingRequest): Promise<Pairing> {
        allow(principal, "account");
        return pairingView(await this.pairingByCode(request.code));
    }

    /**
     * A user approves the machine that shows a code: its key goes into their account, to serve pools the account belongs
     * to; or it takes the place of one of their peons, as a machine paired again does, and gets that peon's key.
     */
    async approvePairing(principal: Principal, request: ApprovePairingRequest): Promise<Pairing> {
        const { accountId } = allow(principal, "account");
        const pools = request.pools ?? [];
        for (const poolId of pools) {
            if (!(await this.inOpenPool(poolId, accountId))) throw new BoardError("notFound", `You belong to no pool ${poolId}: a peon is paired to serve your tAIverns.`);
        }
        const replaces = request.replaces ?? null;
        if (replaces !== null && (await this.replaceableKey(accountId, replaces)) === null) throw new BoardError("notFound", `You have no peon key ${replaces} that a machine could take the place of.`);
        const pairing = await this.pairingByCode(request.code);
        const approved = { ...pairing, approvedAt: this.clock.now(), accountId, poolIds: pools, replacesKeyId: replaces };
        if (!(await this.store.approvePairing(pairing.id, approved.approvedAt, accountId, pools, replaces))) throw new BoardError("conflict", "That machine was approved already.");
        return pairingView(approved);
    }

    // -----------------------------------------------------------------------------------------------------------------

    /** A pool's members, deleted users among them, who stay members so that restoring them brings them back. */
    private async members(poolId: string): Promise<Member[]> {
        const members: Member[] = [];
        for (const member of await this.store.listMembers(poolId)) {
            const account = await this.store.getAccount(member.accountId);
            const deletedAt = account?.deletedAt ?? null;
            members.push({ accountId: member.accountId, name: account?.name ?? "", joinedAt: instant(member.joinedAt), deletedAt: deletedAt === null ? null : instant(deletedAt) });
        }
        return members;
    }

    /** The account, for an admin or the account's own account key; refuses anyone else. */
    private async actFor(principal: Principal, accountId: string): Promise<AccountRow> {
        allow(principal, "account");
        if (!principal.admin && principal.accountId !== accountId) throw new BoardError("forbidden", "An account key acts only for its own account.");
        const account = await this.store.getAccount(accountId);
        if (account === null) throw new BoardError("notFound", `There is no account ${accountId}.`);
        return account;
    }

    /** Whether the account was deleted as a user (and not restored since). */
    private async deleted(accountId: string): Promise<boolean> {
        const account = await this.store.getAccount(accountId);
        return account !== null && account.deletedAt !== null;
    }

    /** Whether a pool is closed, its owner deleted: only admins reach it then, until the owner is restored. */
    private async closed(pool: PoolRow): Promise<boolean> {
        return this.deleted(pool.ownerAccountId);
    }

    /** Whether a principal may reach a pool at all, whether or not it belongs to it: an admin reaches every pool, anyone else open ones. */
    private async reaches(principal: Principal, pool: PoolRow): Promise<boolean> {
        return principal.admin || !(await this.closed(pool));
    }

    /** Whether an account belongs to a pool that is open. */
    private async inOpenPool(poolId: string, accountId: string): Promise<boolean> {
        const pool = await this.store.getPool(poolId);
        return pool !== null && !(await this.closed(pool)) && (await this.store.getMember(poolId, accountId)) !== null;
    }

    /**
     * Tells the worker's connections which pools it serves now: each pool it had joined, `before`, and each it has joined
     * now. One it no longer serves gives its job back and closes its connection.
     */
    private async tellWorker(key: KeyRow, before: readonly string[]): Promise<void> {
        const serves = (await this.keyView(key)).pools ?? [];
        for (const poolId of new Set([...before, ...(await this.store.listWorkerPools(key.id))])) await this.boards.workerPools(poolId, key.id, serves);
    }

    /** The key, without its secret: a worker key with the open pools it has joined, which it serves. */
    private async keyView(key: KeyRow): Promise<Key> {
        if (key.role !== "worker") return keyView(key, null);
        const pools: string[] = [];
        for (const poolId of await this.store.listWorkerPools(key.id)) if (await this.inOpenPool(poolId, key.accountId)) pools.push(poolId);
        return keyView(key, pools);
    }

    /** The ids of the accounts' keys that connect to the pool, revoked ones too: their worker keys, and their client keys for the pool. */
    private async connectingKeys(poolId: string, accountIds: string[]): Promise<string[]> {
        const keys: string[] = [];
        for (const accountId of accountIds) keys.push(...(await this.store.listKeys(accountId)).filter((key) => key.role === "worker" || (key.role === "client" && key.poolId === poolId)).map((key) => key.id));
        return keys;
    }

    private async isMember(principal: Principal, pool: PoolRow): Promise<boolean> {
        if (principal.admin) return true;
        return (await this.store.getMember(pool.id, principal.accountId)) !== null;
    }

    private async memberPool(principal: Principal, poolId: string): Promise<PoolRow> {
        const pool = await this.store.getPool(poolId);
        if (pool === null || !(await this.reaches(principal, pool)) || !(await this.isMember(principal, pool))) throw new BoardError("notFound", `There is no pool ${poolId} that this key's account belongs to.`);
        return pool;
    }

    private async ownedPool(principal: Principal, poolId: string, what = "manages its members"): Promise<PoolRow> {
        allow(principal, "account");
        const pool = await this.memberPool(principal, poolId);
        if (!principal.admin && principal.accountId !== pool.ownerAccountId) throw new BoardError("forbidden", `Only the pool's owner ${what}.`);
        return pool;
    }

    /** A new key for the account, with its secret, which is shown this once; a worker key joins `pools`. */
    private async newKey(accountId: string, role: Role, name: string, poolId: string | null, pools: readonly string[], signInProvider: SignInProvider | null = null): Promise<CreatedKey> {
        const secret = newSecret("taiverns_");
        const key: KeyRow = { id: crypto.randomUUID(), accountId, role, name, poolId, hash: await sha256Hex(secret), createdAt: this.clock.now(), revokedAt: null, signInProvider };
        await this.store.insertKey(key);
        for (const pool of new Set(pools)) await this.store.joinPool(key.id, pool, key.createdAt);
        return { ...(await this.keyView(key)), secret };
    }

    /** Refuses an email another user has. */
    private async freeEmail(email: string, accountId: string | null): Promise<void> {
        const holder = await this.store.getAccountByEmail(email);
        if (holder !== null && holder.id !== accountId) throw new BoardError("conflict", `Another user has the email ${email}.`);
    }

    /**
     * Whether an admin can sign in: an admin who isn't deleted, with an email and an account key that isn't revoked;
     * leaving out an account that is losing its role or being deleted (`keyId` null), or one of its keys being revoked.
     */
    private async adminCanSignIn(accountId: string | null = null, keyId: string | null = null): Promise<boolean> {
        for (const account of await this.store.listAccounts()) {
            if (account.role !== "admin" || account.deletedAt !== null || account.email === null || (account.id === accountId && keyId === null)) continue;
            if ((await this.store.listKeys(account.id)).some((key) => key.role === "account" && key.revokedAt === null && key.id !== keyId)) return true;
        }
        return false;
    }

    /** Refuses a change that would leave no admin who can sign in: the server would wait for a first admin again, whom anyone could become. */
    private async keepAnAdmin(accountId: string, keyId: string | null): Promise<void> {
        if (!(await this.adminCanSignIn(accountId, keyId))) throw new BoardError("conflict", "That would leave no admin who can sign in, and the server open for anyone to set up: make another admin first.");
    }

    /** A worker key, and its secret, for the account: a machine's own, named after it. */
    private async newWorkerKey(accountId: string, machine: string): Promise<{ row: KeyRow; secret: string }> {
        const secret = newSecret("taiverns_");
        return { row: { id: crypto.randomUUID(), accountId, role: "worker", name: machine, poolId: null, hash: await sha256Hex(secret), createdAt: this.clock.now(), revokedAt: null, signInProvider: null }, secret };
    }

    /** One of the account's worker keys, not revoked, whose place a paired machine may take; null if the key is none of those. */
    private async replaceableKey(accountId: string, keyId: string): Promise<KeyRow | null> {
        const key = await this.store.getKey(keyId);
        return key !== null && key.accountId === accountId && key.role === "worker" && key.revokedAt === null ? key : null;
    }

    /** A pairing that waits, by the code a user entered; an expired one is no pairing. */
    private async pairingByCode(code: string): Promise<PairingRow> {
        const pairing = await this.store.getPairingByCode(await sha256Hex(normalCode(code)));
        if (pairing === null || pairing.expiresAt <= this.clock.now()) throw new BoardError("notFound", "No machine waits with that code: check it, or start the peon again for a new one.");
        return pairing;
    }
}

function refuse(code: ErrorCode, message: string): Authorization {
    return { principal: null, refusal: { code, message } };
}

function instant(milliseconds: number): string {
    return new Date(milliseconds).toISOString();
}

function accountView(account: AccountRow): Account {
    return { id: account.id, name: account.name, email: account.email, role: account.role, createdAt: instant(account.createdAt), deletedAt: account.deletedAt === null ? null : instant(account.deletedAt) };
}

function keyView(key: KeyRow, pools: string[] | null): Key {
    return { id: key.id, accountId: key.accountId, role: key.role, name: key.name, pool: key.poolId, pools, createdAt: instant(key.createdAt), revokedAt: key.revokedAt === null ? null : instant(key.revokedAt), signedInWith: key.signInProvider };
}

/** A key as a pool's list of keys has it: a worker key with whether it has joined that pool, and nothing of others. */
function poolKeyView(key: KeyRow, poolId: string, joined: boolean): Key {
    return keyView(key, key.role === "worker" ? (joined ? [poolId] : []) : null);
}

function joinLinkView(link: JoinLinkRow): JoinLink {
    return { id: link.id, pool: link.poolId, accountId: link.accountId, createdAt: instant(link.createdAt), expiresAt: instant(link.expiresAt), usedAt: link.usedAt === null ? null : instant(link.usedAt), machine: link.machine, keyId: link.keyId };
}

function pairingView(pairing: PairingRow): Pairing {
    return { machine: pairing.machine, from: pairing.from, createdAt: instant(pairing.createdAt), expiresAt: instant(pairing.expiresAt), pools: pairing.poolIds, replaces: pairing.replacesKeyId };
}

/** How long a user has to sign in with a provider, from the dashboard's button to the key. */
const signInMs = 10 * 60 * 1000;

/** How long a used join link stays on its pool's list, to say which machine used it. */
const usedJoinLinksKeptMs = 24 * 60 * 60 * 1000;

/** How many pairings may wait at once from one address, and in all. */
export const pairingsPerAddress = 5;
export const pairingsInAll = 1000;

/** The letters of a pairing code: no vowels, so that it spells no words, and nothing that reads as another (0 and O, 1 and I). */
const codeLetters = "BCDFGHJKLMNPQRSTVWXZ23456789";
const codeLength = 8;

/** A pairing code, as stored and compared: 8 letters, about 38 bits, for a code that lives 15 minutes and that only a signed-in user can use. */
export function newPairingCode(): string {
    let code = "";
    while (code.length < codeLength) {
        // Bytes past the last whole run of the alphabet are dropped, so that every letter is as likely.
        for (const byte of crypto.getRandomValues(new Uint8Array(codeLength))) if (byte < 256 - (256 % codeLetters.length) && code.length < codeLength) code += codeLetters[byte % codeLetters.length];
    }
    return code;
}

/** The code as shown, in two halves: ABCD-EFGH. */
function shownCode(code: string): string {
    return `${code.slice(0, codeLength / 2)}-${code.slice(codeLength / 2)}`;
}

/** A code as a user typed it, in any case, with or without its dash and spaces. */
export function normalCode(typed: string): string {
    return typed.toUpperCase().replace(/[\s-]/g, "");
}

function poolView(pool: PoolRow): Pool {
    return { id: pool.id, name: pool.name, ownerAccountId: pool.ownerAccountId, public: pool.public, createdAt: instant(pool.createdAt) };
}
