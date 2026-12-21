// The directory's storage in its Durable Object's SQLite database. The calls are synchronous; the methods are async
// only to fit the DirectoryStore interface.

import { type SignInProvider, signInKeyName, signInProviders } from "@taiverns/shared";
import type { AccountRow, DirectoryStore, JoinLinkRow, KeyRow, MemberRow, PairingRow, PoolRow, SignInRow } from "./directory-store";
import { addMissingColumns, fromNullableJson, hasColumn, hasTable, integer, nullableInteger, nullableText, type Row, SqliteTable, text, toJson } from "./sqlite";

const schema = `
create table if not exists accounts (
    id text primary key,
    name text not null,
    email text,
    role text not null default 'user',
    created_at integer not null,
    deleted_at integer
);
create table if not exists keys (
    id text primary key,
    account_id text not null references accounts(id),
    role text not null,
    name text not null,
    pool_id text references pools(id),
    hash text not null unique,
    created_at integer not null,
    revoked_at integer,
    sign_in_provider text
);
create index if not exists keys_by_account on keys(account_id);
create table if not exists pools (
    id text primary key,
    name text not null,
    owner_account_id text not null references accounts(id),
    public integer not null,
    created_at integer not null
);
create table if not exists members (
    pool_id text not null references pools(id),
    account_id text not null references accounts(id),
    joined_at integer not null,
    primary key (pool_id, account_id)
);
create index if not exists members_by_account on members(account_id);
create table if not exists join_links (
    id text primary key,
    pool_id text not null references pools(id),
    account_id text not null references accounts(id),
    hash text not null unique,
    created_at integer not null,
    expires_at integer not null,
    used_at integer,
    machine text,
    key_id text
);
create index if not exists join_links_by_pool on join_links(pool_id);
create table if not exists pairings (
    id text primary key,
    code_hash text not null unique,
    secret_hash text not null,
    machine text not null,
    address text,
    seen_from text,
    created_at integer not null,
    expires_at integer not null,
    approved_at integer,
    account_id text references accounts(id),
    pool_ids text,
    replaces_key_id text references keys(id)
);
create index if not exists pairings_by_address on pairings(address);
create table if not exists worker_pools (
    key_id text not null references keys(id),
    pool_id text not null references pools(id),
    joined_at integer not null,
    primary key (key_id, pool_id)
);
create index if not exists worker_pools_by_pool on worker_pools(pool_id);
create table if not exists sign_ins (
    state_hash text primary key,
    verifier_hash text not null unique,
    provider text not null,
    redirect_uri text not null,
    expires_at integer not null,
    account_id text references accounts(id),
    error text
);
`;

export class SqliteDirectoryStore extends SqliteTable implements DirectoryStore {
    constructor(sql: SqlStorage) {
        super(sql);
        const workerPoolsAreNew = !hasTable(sql, "worker_pools");
        const signInProvidersAreNew = hasTable(sql, "keys") && !hasColumn(sql, "keys", "sign_in_provider");
        sql.exec(schema);
        // Before each worker key had pools of its own (CONTEXT.md, decision 60), one reached every pool its account belonged
        // to: each keeps those, so that nothing it reached is lost, and nothing is added.
        if (workerPoolsAreNew) sql.exec("insert into worker_pools (key_id, pool_id, joined_at) select keys.id, members.pool_id, max(keys.created_at, members.joined_at) from keys join members on members.account_id = keys.account_id where keys.role = 'worker'");
        addMissingColumns(sql, "accounts", { deleted_at: "integer", role: "text not null default 'user'", email: "text" });
        sql.exec("create unique index if not exists accounts_by_email on accounts(email)");
        // Admin was once a key's role, not a user's: a user who held an admin key is an admin, and the key their account key.
        sql.exec("update accounts set role = 'admin' where id in (select account_id from keys where role = 'admin')");
        sql.exec("update keys set role = 'account' where role = 'admin'");
        addMissingColumns(sql, "keys", { sign_in_provider: "text" });
        addMissingColumns(sql, "pairings", { replaces_key_id: "text" });
        // The account keys made by signing in with a provider before keys said which: named for it by the server then.
        if (signInProvidersAreNew) { for (const provider of signInProviders) sql.exec("update keys set sign_in_provider = ? where role = 'account' and name = ?", provider, signInKeyName(provider)); }
    }

    async insertAccount(account: AccountRow): Promise<void> {
        this.sql.exec("insert into accounts (id, name, email, role, created_at, deleted_at) values (?, ?, ?, ?, ?, ?)", account.id, account.name, account.email, account.role, account.createdAt, account.deletedAt);
    }

    async updateAccount(account: AccountRow): Promise<void> {
        this.sql.exec("update accounts set name = ?, email = ?, role = ?, deleted_at = ? where id = ?", account.name, account.email, account.role, account.deletedAt, account.id);
    }

    async getAccount(id: string): Promise<AccountRow | null> {
        return this.first("select * from accounts where id = ?", [id], toAccount);
    }

    async getAccountByEmail(email: string): Promise<AccountRow | null> {
        return this.first("select * from accounts where email = ?", [email], toAccount);
    }

    async listAccounts(): Promise<AccountRow[]> {
        return this.all("select * from accounts order by created_at, id", [], toAccount);
    }

    async insertKey(key: KeyRow): Promise<void> {
        this.sql.exec("insert into keys (id, account_id, role, name, pool_id, hash, created_at, revoked_at, sign_in_provider) values (?, ?, ?, ?, ?, ?, ?, ?, ?)", key.id, key.accountId, key.role, key.name, key.poolId, key.hash, key.createdAt, key.revokedAt, key.signInProvider);
    }

    async updateKey(key: KeyRow): Promise<void> {
        this.sql.exec("update keys set name = ?, hash = ?, revoked_at = ? where id = ?", key.name, key.hash, key.revokedAt, key.id);
    }

    async getKey(id: string): Promise<KeyRow | null> {
        return this.first("select * from keys where id = ?", [id], toKey);
    }

    async getKeyByHash(hash: string): Promise<KeyRow | null> {
        return this.first("select * from keys where hash = ?", [hash], toKey);
    }

    async listKeys(accountId: string): Promise<KeyRow[]> {
        return this.all("select * from keys where account_id = ? order by created_at, id", [accountId], toKey);
    }

    async insertPool(pool: PoolRow): Promise<void> {
        this.sql.exec("insert into pools (id, name, owner_account_id, public, created_at) values (?, ?, ?, ?, ?)", pool.id, pool.name, pool.ownerAccountId, pool.public ? 1 : 0, pool.createdAt);
    }

    async getPool(id: string): Promise<PoolRow | null> {
        return this.first("select * from pools where id = ?", [id], toPool);
    }

    async listPools(visibleTo: string | null): Promise<PoolRow[]> {
        if (visibleTo === null) return this.all("select * from pools order by created_at, id", [], toPool);
        return this.all("select * from pools where public = 1 or id in (select pool_id from members where account_id = ?) order by created_at, id", [visibleTo], toPool);
    }

    async insertMember(member: MemberRow): Promise<void> {
        this.sql.exec("insert into members (pool_id, account_id, joined_at) values (?, ?, ?) on conflict do nothing", member.poolId, member.accountId, member.joinedAt);
    }

    async deleteMember(poolId: string, accountId: string): Promise<void> {
        this.sql.exec("delete from members where pool_id = ? and account_id = ?", poolId, accountId);
    }

    async getMember(poolId: string, accountId: string): Promise<MemberRow | null> {
        return this.first("select * from members where pool_id = ? and account_id = ?", [poolId, accountId], toMember);
    }

    async listMembers(poolId: string): Promise<MemberRow[]> {
        return this.all("select * from members where pool_id = ? order by joined_at, account_id", [poolId], toMember);
    }

    async listMemberships(accountId: string): Promise<MemberRow[]> {
        return this.all("select * from members where account_id = ? order by joined_at, pool_id", [accountId], toMember);
    }

    async joinPool(keyId: string, poolId: string, joinedAt: number): Promise<void> {
        this.sql.exec("insert into worker_pools (key_id, pool_id, joined_at) values (?, ?, ?) on conflict do nothing", keyId, poolId, joinedAt);
    }

    async leavePool(keyId: string, poolId: string): Promise<boolean> {
        return this.sql.exec("delete from worker_pools where key_id = ? and pool_id = ?", keyId, poolId).rowsWritten > 0;
    }

    async listWorkerPools(keyId: string): Promise<string[]> {
        return this.all("select pool_id from worker_pools where key_id = ? order by joined_at, pool_id", [keyId], (row) => text(row.pool_id));
    }

    async listPoolWorkers(poolId: string): Promise<string[]> {
        return this.all("select key_id from worker_pools where pool_id = ? order by joined_at, key_id", [poolId], (row) => text(row.key_id));
    }

    async leavePoolForAccount(poolId: string, accountId: string): Promise<string[]> {
        const keys = this.all("select key_id from worker_pools where pool_id = ? and key_id in (select id from keys where account_id = ?) order by key_id", [poolId, accountId], (row) => text(row.key_id));
        this.sql.exec("delete from worker_pools where pool_id = ? and key_id in (select id from keys where account_id = ?)", poolId, accountId);
        return keys;
    }

    async insertJoinLink(link: JoinLinkRow): Promise<void> {
        this.sql.exec("insert into join_links (id, pool_id, account_id, hash, created_at, expires_at, used_at, machine, key_id) values (?, ?, ?, ?, ?, ?, ?, ?, ?)", link.id, link.poolId, link.accountId, link.hash, link.createdAt, link.expiresAt, link.usedAt, link.machine, link.keyId);
    }

    async getJoinLink(id: string): Promise<JoinLinkRow | null> {
        return this.first("select * from join_links where id = ?", [id], toJoinLink);
    }

    async getJoinLinkByHash(hash: string): Promise<JoinLinkRow | null> {
        return this.first("select * from join_links where hash = ?", [hash], toJoinLink);
    }

    async listJoinLinks(poolId: string): Promise<JoinLinkRow[]> {
        return this.all("select * from join_links where pool_id = ? order by created_at desc, id", [poolId], toJoinLink);
    }

    async useJoinLink(id: string, usedAt: number, machine: string, keyId: string): Promise<boolean> {
        return this.sql.exec("update join_links set used_at = ?, machine = ?, key_id = ? where id = ? and used_at is null", usedAt, machine, keyId, id).rowsWritten > 0;
    }

    async deleteJoinLink(id: string): Promise<void> {
        this.sql.exec("delete from join_links where id = ?", id);
    }

    async deleteOldJoinLinks(expiredBefore: number, usedBefore: number): Promise<void> {
        this.sql.exec("delete from join_links where (used_at is null and expires_at <= ?) or used_at <= ?", expiredBefore, usedBefore);
    }

    async insertPairing(pairing: PairingRow): Promise<void> {
        this.sql.exec(
            "insert into pairings (id, code_hash, secret_hash, machine, address, seen_from, created_at, expires_at, approved_at, account_id, pool_ids, replaces_key_id) values (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
            pairing.id,
            pairing.codeHash,
            pairing.secretHash,
            pairing.machine,
            pairing.address,
            pairing.from,
            pairing.createdAt,
            pairing.expiresAt,
            pairing.approvedAt,
            pairing.accountId,
            toJson(pairing.poolIds),
            pairing.replacesKeyId,
        );
    }

    async getPairing(id: string): Promise<PairingRow | null> {
        return this.first("select * from pairings where id = ?", [id], toPairing);
    }

    async getPairingByCode(codeHash: string): Promise<PairingRow | null> {
        return this.first("select * from pairings where code_hash = ?", [codeHash], toPairing);
    }

    async approvePairing(id: string, approvedAt: number, accountId: string, poolIds: string[], replacesKeyId: string | null): Promise<boolean> {
        return this.sql.exec("update pairings set approved_at = ?, account_id = ?, pool_ids = ?, replaces_key_id = ? where id = ? and approved_at is null", approvedAt, accountId, toJson(poolIds), replacesKeyId, id).rowsWritten > 0;
    }

    async deletePairing(id: string): Promise<boolean> {
        return this.sql.exec("delete from pairings where id = ?", id).rowsWritten > 0;
    }

    async deleteExpiredPairings(before: number): Promise<void> {
        this.sql.exec("delete from pairings where expires_at <= ?", before);
    }

    async countPairings(address: string | null): Promise<{ fromAddress: number; all: number }> {
        const fromAddress = this.first("select count(*) as count from pairings where address is ?", [address], (row) => integer(row.count)) ?? 0;
        const all = this.first("select count(*) as count from pairings", [], (row) => integer(row.count)) ?? 0;
        return { fromAddress, all };
    }

    async insertSignIn(signIn: SignInRow): Promise<void> {
        // A verifier is the browser's, for one sign-in at a time: one it began before with it is replaced.
        this.sql.exec("insert or replace into sign_ins (state_hash, verifier_hash, provider, redirect_uri, expires_at, account_id, error) values (?, ?, ?, ?, ?, ?, ?)", signIn.stateHash, signIn.verifierHash, signIn.provider, signIn.redirectUri, signIn.expiresAt, signIn.accountId, signIn.error);
    }

    async getSignIn(stateHash: string): Promise<SignInRow | null> {
        return this.first("select * from sign_ins where state_hash = ?", [stateHash], toSignIn);
    }

    async getSignInByVerifier(verifierHash: string): Promise<SignInRow | null> {
        return this.first("select * from sign_ins where verifier_hash = ?", [verifierHash], toSignIn);
    }

    async endSignIn(stateHash: string, accountId: string | null, error: string | null): Promise<boolean> {
        return this.sql.exec("update sign_ins set account_id = ?, error = ? where state_hash = ? and account_id is null and error is null", accountId, error, stateHash).rowsWritten > 0;
    }

    async deleteSignIn(stateHash: string): Promise<boolean> {
        return this.sql.exec("delete from sign_ins where state_hash = ?", stateHash).rowsWritten > 0;
    }

    async deleteExpiredSignIns(before: number): Promise<void> {
        this.sql.exec("delete from sign_ins where expires_at <= ?", before);
    }
}

function toSignIn(row: Row): SignInRow {
    return { stateHash: text(row.state_hash), verifierHash: text(row.verifier_hash), provider: text(row.provider) as SignInProvider, redirectUri: text(row.redirect_uri), expiresAt: integer(row.expires_at), accountId: nullableText(row.account_id), error: nullableText(row.error) };
}

function toJoinLink(row: Row): JoinLinkRow {
    return { id: text(row.id), poolId: text(row.pool_id), accountId: text(row.account_id), hash: text(row.hash), createdAt: integer(row.created_at), expiresAt: integer(row.expires_at), usedAt: nullableInteger(row.used_at), machine: nullableText(row.machine), keyId: nullableText(row.key_id) };
}

function toPairing(row: Row): PairingRow {
    return {
        id: text(row.id),
        codeHash: text(row.code_hash),
        secretHash: text(row.secret_hash),
        machine: text(row.machine),
        address: nullableText(row.address),
        from: nullableText(row.seen_from),
        createdAt: integer(row.created_at),
        expiresAt: integer(row.expires_at),
        approvedAt: nullableInteger(row.approved_at),
        accountId: nullableText(row.account_id),
        poolIds: fromNullableJson<string[]>(row.pool_ids),
        replacesKeyId: nullableText(row.replaces_key_id),
    };
}

function toAccount(row: Row): AccountRow {
    return { id: text(row.id), name: text(row.name), email: nullableText(row.email), role: text(row.role) as AccountRow["role"], createdAt: integer(row.created_at), deletedAt: nullableInteger(row.deleted_at) };
}

function toKey(row: Row): KeyRow {
    return { id: text(row.id), accountId: text(row.account_id), role: text(row.role) as KeyRow["role"], name: text(row.name), poolId: nullableText(row.pool_id), hash: text(row.hash), createdAt: integer(row.created_at), revokedAt: nullableInteger(row.revoked_at), signInProvider: nullableText(row.sign_in_provider) as SignInProvider | null };
}

function toPool(row: Row): PoolRow {
    return { id: text(row.id), name: text(row.name), ownerAccountId: text(row.owner_account_id), public: integer(row.public) === 1, createdAt: integer(row.created_at) };
}

function toMember(row: Row): MemberRow {
    return { poolId: text(row.pool_id), accountId: text(row.account_id), joinedAt: integer(row.joined_at) };
}
