// Accounts and keys: who may call what.

import type { Account, AccountRole, CreatedKey, ErrorResponse, Job, Key, Me, Pool } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import type { DirectoryObject } from "../src/directory-object";
import { SqliteDirectoryStore } from "../src/sqlite-directory-store";
import { addMember, adminKey, call, callJson, expectJson, JobWatcher, newKey, newUser, newPool, postJob, record, sha256Of, type User } from "./helpers";

describe("keys", () => {
    it("refuses a call without a key, or with a key the server doesn't know", async () => {
        const user = await newUser();
        expect((await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/jobs`, null, { kind: "test.echo" })).body.error.code).toBe("unauthorized");
        expect((await call("GET", "/accounts", "taiverns_not-a-key")).status).toBe(401);
        expect((await call("GET", "/pools", null)).status).toBe(401);
        expect((await call("HEAD", `/pools/${user.pool.id}/files/${"0".repeat(64)}`, "taiverns_not-a-key")).status).toBe(401);
    });

    it("refuses a key of the wrong role for each call", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const doneReport = { attempt: 1, result: { output: null, files: [] }, record };
        const refusals: [string, string, string, unknown][] = [
            [user.worker.secret, "POST", jobs, { kind: "test.echo" }],
            [user.key.secret, "POST", jobs, { kind: "test.echo" }],
            [adminKey, "POST", jobs, { kind: "test.echo" }],
            [user.worker.secret, "GET", `${jobs}/${job.id}`, undefined],
            [user.worker.secret, "POST", `${jobs}/${job.id}/cancel`, undefined],
            [user.client.secret, "POST", `${jobs}/${job.id}/done`, doneReport],
            [user.client.secret, "POST", `${jobs}/${job.id}/failed`, { attempt: 1, error: { message: "no" } }],
            [user.client.secret, "POST", "/accounts", { name: "another" }],
            [user.key.secret, "GET", "/accounts", undefined],
            [user.worker.secret, "GET", `/accounts/${user.account.id}/keys`, undefined],
            [user.client.secret, "POST", `/accounts/${user.account.id}/keys`, { role: "client", name: "mine too", pool: user.pool.id }],
            [user.key.secret, "PUT", `/accounts/${user.account.id}/role`, { role: "admin" }],
            [user.client.secret, "POST", "/pools", { name: "a pool of the client's" }],
        ];
        for (const [key, method, path, body] of refusals) {
            const response = await callJson<ErrorResponse>(method, path, key, body);
            expect([method, path, response.status, response.body.error.code]).toEqual([method, path, 403, "forbidden"]);
        }
        for (const key of [user.client.secret, user.key.secret]) {
            const socket = await call("GET", `/pools/${user.pool.id}/workers/connect`, key, undefined, { Upgrade: "websocket" });
            expect([socket.status, socket.webSocket]).toEqual([403, null]);
        }
        const workerWatching = await call("GET", `${jobs}/${job.id}/events`, user.worker.secret, undefined, { Upgrade: "websocket" });
        expect([workerWatching.status, workerWatching.webSocket]).toEqual([403, null]);
    });

    it("hides one account's jobs from another's quest givers in the same pool, but not from an admin", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a fellow user");
        await addMember(owner, owner.pool.id, fellow);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: owner.pool.id });
        const jobs = `/pools/${owner.pool.id}/jobs`;
        const job = await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" });
        expect((await callJson<ErrorResponse>("GET", `${jobs}/${job.id}`, fellowClient.secret)).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", `${jobs}/${job.id}/cancel`, fellowClient.secret)).status).toBe(404);
        expect((await expectJson<{ id: string }>(200, "GET", `${jobs}/${job.id}`, adminKey)).id).toBe(job.id);
    });

    it("refuses a key once it is revoked", async () => {
        const user = await newUser();
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const revoked = await expectJson<Key>(200, "DELETE", `/accounts/${user.account.id}/keys/${user.client.id}`, user.key.secret);
        expect(revoked.revokedAt).not.toBeNull();
        expect((await call("POST", `/pools/${user.pool.id}/jobs`, user.client.secret, { kind: "test.echo" })).status).toBe(401);
    });

    it("creates accounts and keys for an admin, shows a key's secret once, and stores only its hash", async () => {
        const accountName = "a user";
        const account = await expectJson<Account>(201, "POST", "/accounts", adminKey, { name: accountName });
        expect(account.name).toBe(accountName);
        expect(await expectJson<Account[]>(200, "GET", "/accounts", adminKey)).toEqual([account]);

        const keyName = "the peon in the attic";
        const key = await newKey(account.id, "worker", keyName);
        expect((await expectJson<Me>(200, "GET", "/me", key.secret)).key?.id).toBe(key.id);
        const listed = await expectJson<Key[]>(200, "GET", `/accounts/${account.id}/keys`, adminKey);
        expect(listed).toEqual([{ id: key.id, accountId: account.id, role: "worker", name: keyName, pool: null, createdAt: key.createdAt, revokedAt: null }]);
        expect(JSON.stringify(listed)).not.toContain(key.secret);

        expect((await callJson<ErrorResponse>("POST", "/accounts/no-such-account/keys", adminKey, { role: "client", name: "x" })).status).toBe(404);
        // Admin is a user's role, not a key's: not even the admin key makes an admin key.
        for (const role of ["user", "admin"]) expect([role, (await callJson<ErrorResponse>("POST", `/accounts/${account.id}/keys`, adminKey, { role, name: "x" })).body.error.code]).toEqual([role, "invalid"]);
    });

    it("lets an account key manage its own account's keys, and no other account's", async () => {
        const user = await newUser();
        const stranger = await newUser("a stranger");
        const keys = `/accounts/${user.account.id}/keys`;
        expect((await expectJson<Key[]>(200, "GET", keys, user.key.secret)).map((key) => [key.role, key.pool])).toEqual([["account", null], ["client", user.pool.id], ["worker", null]]);

        const refusals: [unknown, number, string][] = [
            [{ role: "client", name: "x" }, 400, "invalid"],
            [{ role: "worker", name: "x", pool: user.pool.id }, 400, "invalid"],
            [{ role: "client", name: "x", pool: stranger.pool.id }, 404, "notFound"],
        ];
        for (const [body, status, code] of refusals) {
            const response = await callJson<ErrorResponse>("POST", keys, user.key.secret, body);
            expect([body, response.status, response.body.error.code]).toEqual([body, status, code]);
        }
        expect((await callJson<ErrorResponse>("GET", `/accounts/${stranger.account.id}/keys`, user.key.secret)).status).toBe(403);
        expect((await callJson<ErrorResponse>("DELETE", `/accounts/${stranger.account.id}/keys/${stranger.client.id}`, user.key.secret)).status).toBe(403);
        expect((await callJson<ErrorResponse>("DELETE", `${keys}/${stranger.client.id}`, user.key.secret)).status).toBe(404);
    });

});

describe("roles", () => {
    const setRole = (user: User, role: AccountRole, key = adminKey) => expectJson<Account>(200, "PUT", `/accounts/${user.account.id}/role`, key, { role });

    it("makes each user a user unless an admin asks for an admin, and lets only an admin change it", async () => {
        const made = await expectJson<Account>(201, "POST", "/accounts", adminKey, { name: "a user" });
        const madeAdmin = await expectJson<Account>(201, "POST", "/accounts", adminKey, { name: "an admin", role: "admin" });
        expect([made.role, madeAdmin.role]).toEqual(["user", "admin"]);

        const user = await newUser();
        const other = await newUser("another user");
        expect((await callJson<ErrorResponse>("PUT", `/accounts/${user.account.id}/role`, user.key.secret, { role: "admin" })).status).toBe(403);
        expect((await setRole(user, "admin")).role).toBe("admin");
        expect((await expectJson<Account[]>(200, "GET", "/accounts", adminKey)).find((account) => account.id === user.account.id)?.role).toBe("admin");
        expect((await setRole(other, "admin", user.key.secret)).role).toBe("admin");
        expect((await setRole(other, "user", user.key.secret)).role).toBe("user");

        expect((await callJson<ErrorResponse>("PUT", `/accounts/${user.account.id}/role`, adminKey, { role: "owner" })).body.error.code).toBe("invalid");
        expect((await callJson<ErrorResponse>("PUT", "/accounts/no-such-account/role", adminKey, { role: "admin" })).status).toBe(404);
    });

    it("lets an admin's own account key do what the admin key does, from its next call, and no more once they are a user again", async () => {
        const admin = await newUser("an admin");
        const stranger = await newUser("a stranger");
        const strangersBoard = `/pools/${stranger.pool.id}/board`;
        expect((await call("GET", "/accounts", admin.key.secret)).status).toBe(403);
        expect((await call("GET", strangersBoard, admin.key.secret)).status).toBe(404);

        await setRole(admin, "admin");
        expect((await expectJson<Me>(200, "GET", "/me", admin.key.secret)).admin).toBe(true);
        expect((await expectJson<Account[]>(200, "GET", "/accounts", admin.key.secret)).map((account) => account.id)).toContain(stranger.account.id);
        expect((await expectJson<Pool[]>(200, "GET", "/pools", admin.key.secret)).map((pool) => pool.id)).toEqual(expect.arrayContaining([admin.pool.id, stranger.pool.id]));
        await expectJson(200, "GET", strangersBoard, admin.key.secret);
        const job = await postJob(stranger.pool.id, stranger.client.secret, { kind: "test.echo" });
        const watcher = await JobWatcher.open(stranger.pool.id, admin.key.secret, job.id);
        expect((await watcher.expect("state")).job.id).toBe(job.id);
        watcher.close();
        expect((await expectJson<Job>(200, "POST", `/pools/${stranger.pool.id}/jobs/${job.id}/cancel`, admin.key.secret)).state).toBe("cancelled");

        await setRole(admin, "user");
        const watching = await call("GET", `/pools/${admin.pool.id}/jobs/${(await postJob(admin.pool.id, admin.client.secret, { kind: "test.echo" })).id}/events`, admin.key.secret, undefined, { Upgrade: "websocket" });
        expect([watching.status, watching.webSocket]).toEqual([403, null]);
        expect((await expectJson<Me>(200, "GET", "/me", admin.key.secret)).admin).toBe(false);
        expect((await call("GET", "/accounts", admin.key.secret)).status).toBe(403);
        expect((await call("GET", strangersBoard, admin.key.secret)).status).toBe(404);
    });

    it("gives an admin's quest givers and peons no more than any user's", async () => {
        const admin = await newUser("an admin");
        const stranger = await newUser("a stranger");
        await setRole(admin, "admin");
        for (const key of [admin.client.secret, admin.worker.secret]) {
            expect((await expectJson<Me>(200, "GET", "/me", key)).admin).toBe(false);
            expect((await call("GET", "/accounts", key)).status).toBe(403);
            expect((await call("GET", `/pools/${stranger.pool.id}/board`, key)).status).toBe(404);
        }
    });

    it("lets an admin open tAIverns of their own, or another user's; the admin key, which has no account, names the owner", async () => {
        const admin = await newUser("an admin");
        const user = await newUser();
        await setRole(admin, "admin");
        expect(await newPool(admin.key.secret, "the admin's own")).toMatchObject({ ownerAccountId: admin.account.id, public: false });
        expect((await expectJson<Pool>(201, "POST", "/pools", admin.key.secret, { name: "a user's", ownerAccountId: user.account.id })).ownerAccountId).toBe(user.account.id);
        expect((await expectJson<Pool>(201, "POST", "/pools", adminKey, { name: "by the admin key", ownerAccountId: admin.account.id })).ownerAccountId).toBe(admin.account.id);
        expect((await callJson<ErrorResponse>("POST", "/pools", adminKey, { name: "no owner" })).body.error.code).toBe("invalid");
        expect((await callJson<ErrorResponse>("POST", "/pools", user.key.secret, { name: "the admin's", ownerAccountId: admin.account.id })).status).toBe(403);
    });

    it("makes a user who held an admin key, from before admin was a user's role, an admin, and that key their account key", async () => {
        const user = await newUser("held an admin key");
        const secret = "taiverns_an-old-admin-key";
        const hash = await sha256Of(secret);
        await runInDurableObject(env.DIRECTORY.get(env.DIRECTORY.idFromName("directory")), (_: DirectoryObject, state: DurableObjectState) => {
            state.storage.sql.exec("insert into keys (id, account_id, role, name, pool_id, hash, created_at, revoked_at) values (?, ?, 'admin', 'an old admin key', null, ?, 0, null)", "an-old-admin-key", user.account.id, hash);
            new SqliteDirectoryStore(state.storage.sql);
        });
        const me = await expectJson<Me>(200, "GET", "/me", secret);
        expect([me.role, me.admin, me.account?.role]).toEqual(["account", true, "admin"]);
    });
});
