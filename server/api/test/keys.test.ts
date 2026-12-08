// Accounts and keys: who may call what.

import type { Account, CreatedKey, ErrorResponse, Key, Me } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addMember, adminKey, call, callJson, expectJson, newKey, newUser, newPool, postJob, record } from "./helpers";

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
            [user.key.secret, "POST", `/accounts/${user.account.id}/keys`, { role: "admin", name: "mine now" }],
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
        expect((await callJson<ErrorResponse>("POST", `/accounts/${account.id}/keys`, adminKey, { role: "user", name: "x" })).body.error.code).toBe("invalid");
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

    it("lets a stored admin key do what the admin secret does", async () => {
        const user = await newUser();
        const admin = await newKey(user.account.id, "admin", "an admin");
        expect((await expectJson<Account[]>(200, "GET", "/accounts", admin.secret)).map((account) => account.id)).toEqual([user.account.id]);
        const pool = await expectJson<{ ownerAccountId: string }>(201, "POST", "/pools", admin.secret, { name: "opened by an admin", ownerAccountId: user.account.id });
        expect(pool.ownerAccountId).toBe(user.account.id);
        expect((await callJson<ErrorResponse>("POST", "/pools", admin.secret, { name: "no owner" })).status).toBe(400);
        expect(await newPool(user.key.secret, "another")).toMatchObject({ ownerAccountId: user.account.id, public: false });
    });
});
