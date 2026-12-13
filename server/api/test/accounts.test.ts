// Deleting users and restoring them (CONTEXT.md, decision 44): a deleted user's keys, the pools they own, who may do
// either, and what a deleted user can't be given.

import type { Account, CreatedJoinLink, ErrorResponse, Job, Me, Member, NewPairing, PairingStatus, Pool } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import type { AccountRow } from "../src/directory-store";
import { dropColumns } from "../src/sqlite";
import { SqliteDirectoryStore } from "../src/sqlite-directory-store";
import { addMember, adminKey, call, callJson, expectJson, joinPool, newUser, postJob, TestWorker } from "./helpers";

const sorted = (ids: string[]) => [...ids].sort();

describe("deleting users", () => {
    it("stops a deleted user's keys and closes the pools they own to all but admins, until an admin restores them", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        await addMember(owner, owner.pool.id, fellow);
        const both = sorted([owner.pool.id, fellow.pool.id]);
        expect(sorted((await expectJson<Me>(200, "GET", "/me", fellow.key.secret)).pools)).toEqual(both);

        const deleted = await expectJson<Account>(200, "DELETE", `/accounts/${owner.account.id}`, owner.key.secret);
        expect(deleted.deletedAt).not.toBeNull();
        for (const key of [owner.key, owner.client, owner.worker]) expect((await call("GET", "/me", key.secret)).status).toBe(401);
        expect((await call("POST", `/pools/${owner.pool.id}/jobs`, owner.client.secret, { kind: "test.echo" })).status).toBe(401);
        for (const path of [`/pools/${owner.pool.id}`, `/pools/${owner.pool.id}/members`, `/pools/${owner.pool.id}/board`]) expect([path, (await call("GET", path, fellow.key.secret)).status]).toEqual([path, 404]);
        expect((await expectJson<Pool[]>(200, "GET", "/pools", fellow.key.secret)).map((pool) => pool.id)).toEqual([fellow.pool.id]);
        expect((await expectJson<Me>(200, "GET", "/me", fellow.key.secret)).pools).toEqual([fellow.pool.id]);

        expect(await expectJson<Account[]>(200, "GET", "/accounts", adminKey)).toContainEqual(deleted);
        expect((await expectJson<Pool>(200, "GET", `/pools/${owner.pool.id}`, adminKey)).id).toBe(owner.pool.id);
        const members = await expectJson<Member[]>(200, "GET", `/pools/${owner.pool.id}/members`, adminKey);
        expect(Object.fromEntries(members.map((member) => [member.accountId, member.deletedAt]))).toEqual({ [owner.account.id]: deleted.deletedAt, [fellow.account.id]: null });
        await expectJson(200, "DELETE", `/accounts/${owner.account.id}/keys/${owner.worker.id}`, adminKey);

        const restored = await expectJson<Account>(200, "POST", `/accounts/${owner.account.id}/restore`, adminKey);
        expect(restored).toEqual({ ...deleted, deletedAt: null });
        expect((await expectJson<Me>(200, "GET", "/me", owner.key.secret)).account).toEqual(restored);
        expect((await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" })).accountId).toBe(owner.account.id);
        expect((await call("GET", "/me", owner.worker.secret)).status).toBe(401);
        expect(sorted((await expectJson<Me>(200, "GET", "/me", fellow.key.secret)).pools)).toEqual(both);
        expect((await expectJson<Pool>(200, "GET", `/pools/${owner.pool.id}`, fellow.key.secret)).id).toBe(owner.pool.id);
    });

    it("keeps a deleted user a member of others' pools, which stay open to the rest, and keeps their quests there", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        await addMember(owner, owner.pool.id, fellow);
        const fellowClient = await expectJson<{ secret: string }>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: owner.pool.id });
        const posted = await postJob(owner.pool.id, fellowClient.secret, { kind: "test.echo" });

        const deleted = await expectJson<Account>(200, "DELETE", `/accounts/${fellow.account.id}`, adminKey);
        expect((await call("GET", `/pools/${owner.pool.id}/board`, fellowClient.secret)).status).toBe(401);
        expect((await expectJson<Member[]>(200, "GET", `/pools/${owner.pool.id}/members`, owner.key.secret)).find((member) => member.accountId === fellow.account.id)?.deletedAt).toBe(deleted.deletedAt);
        expect((await expectJson<Job>(200, "GET", `/pools/${owner.pool.id}/jobs/${posted.id}`, owner.key.secret)).state).toBe(posted.state);

        await expectJson(200, "POST", `/accounts/${fellow.account.id}/restore`, adminKey);
        expect((await expectJson<Job>(200, "GET", `/pools/${owner.pool.id}/jobs/${posted.id}`, fellowClient.secret)).id).toBe(posted.id);
    });

    it("closes the connections of a deleted user's peons, and of every peon in the pools they own", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        await addMember(owner, owner.pool.id, fellow);
        await addMember(fellow, fellow.pool.id, owner);
        await joinPool(fellow, owner.pool.id, fellow.worker.id);
        await joinPool(owner, fellow.pool.id, owner.worker.id);
        const fellowInOwners = await TestWorker.start(owner.pool.id, fellow.worker.secret);
        const ownerInFellows = await TestWorker.start(fellow.pool.id, owner.worker.secret);
        const fellowInOwn = await TestWorker.start(fellow.pool.id, fellow.worker.secret);

        await expectJson(200, "DELETE", `/accounts/${owner.account.id}`, adminKey);
        await Promise.all([fellowInOwners.closed, ownerInFellows.closed]);
        expect(await fellowInOwn.ready()).toBeNull();
        expect((await call("GET", `/pools/${owner.pool.id}/workers/connect`, fellow.worker.secret, undefined, { Upgrade: "websocket" })).status).toBe(404);
        expect((await call("GET", `/pools/${fellow.pool.id}/workers/connect`, owner.worker.secret, undefined, { Upgrade: "websocket" })).status).toBe(401);

        await expectJson(200, "POST", `/accounts/${owner.account.id}/restore`, adminKey);
        const back = await TestWorker.start(owner.pool.id, fellow.worker.secret);
        expect(await back.ready()).toBeNull();
        back.close();
        fellowInOwn.close();
    });

    it("lets a user delete only their own account, with their account key, and only an admin restore one", async () => {
        const user = await newUser();
        const stranger = await newUser("a stranger");
        const account = `/accounts/${user.account.id}`;
        const refusals: [string, string, string][] = [
            [stranger.key.secret, "DELETE", account],
            [user.client.secret, "DELETE", account],
            [user.worker.secret, "DELETE", account],
            [user.key.secret, "POST", `${account}/restore`],
        ];
        for (const [key, method, path] of refusals) {
            const response = await callJson<ErrorResponse>(method, path, key);
            expect([method, path, response.status, response.body.error.code]).toEqual([method, path, 403, "forbidden"]);
        }
        for (const [method, path] of [["DELETE", "/accounts/no-such-account"], ["POST", "/accounts/no-such-account/restore"]] as const) expect((await callJson<ErrorResponse>(method, path, adminKey)).body.error.code).toBe("notFound");

        const deleted = await expectJson<Account>(200, "DELETE", account, adminKey);
        expect(await expectJson<Account>(200, "DELETE", account, adminKey)).toEqual(deleted);
        const restored = await expectJson<Account>(200, "POST", `${account}/restore`, adminKey);
        expect(await expectJson<Account>(200, "POST", `${account}/restore`, adminKey)).toEqual(restored);
    });

    it("gives a deleted user no new keys, pools or memberships, and no peon by their join link or pairing", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        const link = await expectJson<CreatedJoinLink>(201, "POST", `/pools/${owner.pool.id}/join-links`, owner.key.secret);
        const pairing = (await (await call("POST", "/pairings", null, { machine: "a machine" })).json()) as NewPairing;
        await expectJson(200, "POST", "/pairings/approve", owner.key.secret, { code: pairing.code, pools: [owner.pool.id] });

        await expectJson(200, "DELETE", `/accounts/${owner.account.id}`, adminKey);
        const refusals: [string | null, string, string, unknown, string][] = [
            [adminKey, "POST", `/accounts/${owner.account.id}/keys`, { role: "account", name: "another key" }, "conflict"],
            [adminKey, "POST", "/pools", { name: "a pool of theirs", ownerAccountId: owner.account.id }, "conflict"],
            [fellow.key.secret, "POST", `/pools/${fellow.pool.id}/members`, { accountId: owner.account.id }, "conflict"],
            [null, "POST", "/join-links/use", { code: link.code, machine: "another machine" }, "notFound"],
        ];
        for (const [key, method, path, body, code] of refusals) expect([method, path, (await callJson<ErrorResponse>(method, path, key, body)).body.error.code]).toEqual([method, path, code]);
        expect((await expectJson<PairingStatus>(200, "GET", `/pairings/${pairing.id}`, pairing.secret)).state).toBe("expired");
    });

    it("keeps the accounts of a directory made before users could be deleted or had roles or emails, none of them deleted, each a user, with no email", async () => {
        const older: AccountRow = { id: "an-older-account", name: "a user", email: null, role: "user", createdAt: 1, deletedAt: null };
        const directory = env.DIRECTORY.get(env.DIRECTORY.idFromName("a directory made before"));
        const kept = await runInDurableObject(directory, async (_, state) => {
            const sql = state.storage.sql;
            sql.exec("drop index accounts_by_email");
            dropColumns(sql, "accounts", ["deleted_at", "role", "email"]);
            sql.exec("insert into accounts (id, name, created_at) values (?, ?, ?)", older.id, older.name, older.createdAt);
            return new SqliteDirectoryStore(sql).getAccount(older.id);
        });
        expect(kept).toEqual(older);
    });
});
