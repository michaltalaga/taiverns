// The directory's storage in its Durable Object's SQLite database. The calls are synchronous; the methods are async
// only to fit the DirectoryStore interface.

import type { AccountRow, DirectoryStore, KeyRow, MemberRow, PoolRow } from "./directory-store";
import { integer, nullableInteger, nullableText, type Row, SqliteTable, text } from "./sqlite";

const schema = `
create table if not exists accounts (
    id text primary key,
    name text not null,
    created_at integer not null
);
create table if not exists keys (
    id text primary key,
    account_id text not null references accounts(id),
    role text not null,
    name text not null,
    pool_id text references pools(id),
    hash text not null unique,
    created_at integer not null,
    revoked_at integer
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
`;

export class SqliteDirectoryStore extends SqliteTable implements DirectoryStore {
    constructor(sql: SqlStorage) {
        super(sql);
        sql.exec(schema);
    }

    async insertAccount(account: AccountRow): Promise<void> {
        this.sql.exec("insert into accounts (id, name, created_at) values (?, ?, ?)", account.id, account.name, account.createdAt);
    }

    async getAccount(id: string): Promise<AccountRow | null> {
        return this.first("select * from accounts where id = ?", [id], toAccount);
    }

    async listAccounts(): Promise<AccountRow[]> {
        return this.all("select * from accounts order by created_at, id", [], toAccount);
    }

    async insertKey(key: KeyRow): Promise<void> {
        this.sql.exec("insert into keys (id, account_id, role, name, pool_id, hash, created_at, revoked_at) values (?, ?, ?, ?, ?, ?, ?, ?)", key.id, key.accountId, key.role, key.name, key.poolId, key.hash, key.createdAt, key.revokedAt);
    }

    async updateKey(key: KeyRow): Promise<void> {
        this.sql.exec("update keys set name = ?, revoked_at = ? where id = ?", key.name, key.revokedAt, key.id);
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
}

function toAccount(row: Row): AccountRow {
    return { id: text(row.id), name: text(row.name), createdAt: integer(row.created_at) };
}

function toKey(row: Row): KeyRow {
    return { id: text(row.id), accountId: text(row.account_id), role: text(row.role) as KeyRow["role"], name: text(row.name), poolId: nullableText(row.pool_id), hash: text(row.hash), createdAt: integer(row.created_at), revokedAt: nullableInteger(row.revoked_at) };
}

function toPool(row: Row): PoolRow {
    return { id: text(row.id), name: text(row.name), ownerAccountId: text(row.owner_account_id), public: integer(row.public) === 1, createdAt: integer(row.created_at) };
}

function toMember(row: Row): MemberRow {
    return { poolId: text(row.pool_id), accountId: text(row.account_id), joinedAt: integer(row.joined_at) };
}
