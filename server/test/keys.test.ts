// Accounts and keys: who may call what.

import type { Account, CreatedKey, ErrorResponse, Key } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addMember, adminKey, call, callJson, expectJson, newKey, newPatron, newPool, postJob, record } from "./helpers";

describe("keys", () => {
    it("refuses a call without a key, or with a key the server doesn't know", async () => {
        const patron = await newPatron();
        expect((await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs`, null, { kind: "test.echo" })).body.error.code).toBe("unauthorized");
        expect((await call("GET", "/accounts", "taiverns_not-a-key")).status).toBe(401);
        expect((await call("GET", "/pools", null)).status).toBe(401);
        expect((await call("HEAD", `/pools/${patron.pool.id}/files/${"0".repeat(64)}`, "taiverns_not-a-key")).status).toBe(401);
    });

    it("refuses a key of the wrong role for each call", async () => {
        const patron = await newPatron();
        const jobs = `/pools/${patron.pool.id}/jobs`;
        const job = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const doneReport = { attempt: 1, result: { output: null, files: [] }, record };
        const refusals: [string, string, string, unknown][] = [
            [patron.worker.secret, "POST", jobs, { kind: "test.echo" }],
            [patron.key.secret, "POST", jobs, { kind: "test.echo" }],
            [adminKey, "POST", jobs, { kind: "test.echo" }],
            [patron.worker.secret, "GET", `${jobs}/${job.id}`, undefined],
            [patron.worker.secret, "POST", `${jobs}/${job.id}/cancel`, undefined],
            [patron.client.secret, "POST", `${jobs}/${job.id}/done`, doneReport],
            [patron.client.secret, "POST", `${jobs}/${job.id}/failed`, { attempt: 1, error: { message: "no" } }],
            [patron.key.secret, "POST", `/pools/${patron.pool.id}/files`, { sha256: "0".repeat(64), size: 1 }],
            [patron.client.secret, "POST", "/accounts", { name: "another" }],
            [patron.key.secret, "GET", "/accounts", undefined],
            [patron.worker.secret, "GET", `/accounts/${patron.account.id}/keys`, undefined],
            [patron.client.secret, "POST", `/accounts/${patron.account.id}/keys`, { role: "client", name: "mine too", pool: patron.pool.id }],
            [patron.key.secret, "POST", `/accounts/${patron.account.id}/keys`, { role: "admin", name: "mine now" }],
            [patron.client.secret, "POST", "/pools", { name: "a pool of the client's" }],
        ];
        for (const [key, method, path, body] of refusals) {
            const response = await callJson<ErrorResponse>(method, path, key, body);
            expect([method, path, response.status, response.body.error.code]).toEqual([method, path, 403, "forbidden"]);
        }
        for (const key of [patron.client.secret, patron.key.secret]) {
            const socket = await call("GET", `/pools/${patron.pool.id}/workers/connect`, key, undefined, { Upgrade: "websocket" });
            expect([socket.status, socket.webSocket]).toEqual([403, null]);
        }
        const workerWatching = await call("GET", `${jobs}/${job.id}/events`, patron.worker.secret, undefined, { Upgrade: "websocket" });
        expect([workerWatching.status, workerWatching.webSocket]).toEqual([403, null]);
    });

    it("hides one account's jobs from another's quest givers in the same pool, but not from an admin", async () => {
        const owner = await newPatron("the owner");
        const fellow = await newPatron("a fellow patron");
        await addMember(owner, owner.pool.id, fellow);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: owner.pool.id });
        const jobs = `/pools/${owner.pool.id}/jobs`;
        const job = await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" });
        expect((await callJson<ErrorResponse>("GET", `${jobs}/${job.id}`, fellowClient.secret)).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", `${jobs}/${job.id}/cancel`, fellowClient.secret)).status).toBe(404);
        expect((await expectJson<{ id: string }>(200, "GET", `${jobs}/${job.id}`, adminKey)).id).toBe(job.id);
    });

    it("refuses a key once it is revoked", async () => {
        const patron = await newPatron();
        await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        const revoked = await expectJson<Key>(200, "DELETE", `/accounts/${patron.account.id}/keys/${patron.client.id}`, patron.key.secret);
        expect(revoked.revokedAt).not.toBeNull();
        expect((await call("POST", `/pools/${patron.pool.id}/jobs`, patron.client.secret, { kind: "test.echo" })).status).toBe(401);
    });

    it("creates accounts and keys for an admin, shows a key's secret once, and stores only its hash", async () => {
        const account = await expectJson<Account>(201, "POST", "/accounts", adminKey, { name: "a patron" });
        expect(account.name).toBe("a patron");
        expect(await expectJson<Account[]>(200, "GET", "/accounts", adminKey)).toEqual([account]);

        const key = await newKey(account.id, "worker", "the peon in the attic");
        expect(key.secret.startsWith("taiverns_")).toBe(true);
        const listed = await expectJson<Key[]>(200, "GET", `/accounts/${account.id}/keys`, adminKey);
        expect(listed).toEqual([{ id: key.id, accountId: account.id, role: "worker", name: "the peon in the attic", pool: null, createdAt: key.createdAt, revokedAt: null }]);
        expect(JSON.stringify(listed)).not.toContain(key.secret);

        expect((await callJson<ErrorResponse>("POST", "/accounts/no-such-account/keys", adminKey, { role: "client", name: "x" })).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", `/accounts/${account.id}/keys`, adminKey, { role: "patron", name: "x" })).body.error).toEqual({ code: "invalid", message: "role must be one of client, worker, account, admin." });
    });

    it("lets an account key manage its own account's keys, and no other account's", async () => {
        const patron = await newPatron();
        const stranger = await newPatron("a stranger");
        const keys = `/accounts/${patron.account.id}/keys`;
        expect((await expectJson<Key[]>(200, "GET", keys, patron.key.secret)).map((key) => [key.role, key.pool])).toEqual([["account", null], ["client", patron.pool.id], ["worker", null]]);

        const refusals: [unknown, number, string][] = [
            [{ role: "client", name: "x" }, 400, "pool must be given for a client key: the pool it posts to."],
            [{ role: "worker", name: "x", pool: patron.pool.id }, 400, "pool is only for client keys."],
            [{ role: "client", name: "x", pool: stranger.pool.id }, 404, `Account ${patron.account.id} doesn't belong to a pool ${stranger.pool.id}.`],
        ];
        for (const [body, status, message] of refusals) {
            const response = await callJson<ErrorResponse>("POST", keys, patron.key.secret, body);
            expect([response.status, response.body.error.message]).toEqual([status, message]);
        }
        expect((await callJson<ErrorResponse>("GET", `/accounts/${stranger.account.id}/keys`, patron.key.secret)).status).toBe(403);
        expect((await callJson<ErrorResponse>("DELETE", `/accounts/${stranger.account.id}/keys/${stranger.client.id}`, patron.key.secret)).status).toBe(403);
        expect((await callJson<ErrorResponse>("DELETE", `${keys}/${stranger.client.id}`, patron.key.secret)).status).toBe(404);
    });

    it("lets a stored admin key do what the admin secret does", async () => {
        const patron = await newPatron();
        const admin = await newKey(patron.account.id, "admin", "an admin");
        expect((await expectJson<Account[]>(200, "GET", "/accounts", admin.secret)).map((account) => account.id)).toEqual([patron.account.id]);
        const pool = await expectJson<{ ownerAccountId: string }>(201, "POST", "/pools", admin.secret, { name: "opened by an admin", ownerAccountId: patron.account.id });
        expect(pool.ownerAccountId).toBe(patron.account.id);
        expect((await callJson<ErrorResponse>("POST", "/pools", admin.secret, { name: "no owner" })).status).toBe(400);
        expect(await newPool(patron.key.secret, "another")).toMatchObject({ ownerAccountId: patron.account.id, public: false });
    });
});
