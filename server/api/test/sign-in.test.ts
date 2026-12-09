// Setting the server up, signing in with an email and a password, and keeping an admin who can sign in (CONTEXT.md,
// decision 45).

import type { Account, ErrorResponse, Me, SetupResponse, SetupStatus } from "@taiverns/shared";
import { abortAllDurableObjects, reset } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import { adminKey, callJson, expectJson, newEmail, newUser } from "./helpers";

describe("setting the server up", () => {
    it("makes whoever comes first the first admin, with an account key for a password, and nobody after", async () => {
        await reset();
        await abortAllDurableObjects();
        expect(await expectJson<SetupStatus>(200, "GET", "/setup", null)).toEqual({ open: true });

        const email = newEmail("the first");
        const first = await expectJson<SetupResponse>(201, "POST", "/setup", null, { name: "the first", email: email.toUpperCase() });
        expect([first.account.role, first.account.email, first.key.role, first.key.accountId]).toEqual(["admin", email, "account", first.account.id]);
        const me = await expectJson<Me>(200, "GET", "/me", first.key.secret);
        expect([me.admin, me.account.id]).toEqual([true, first.account.id]);

        expect(await expectJson<SetupStatus>(200, "GET", "/setup", null)).toEqual({ open: false });
        expect((await callJson<ErrorResponse>("POST", "/setup", null, { name: "the second", email: newEmail("the second") })).status).toBe(409);
    });
});

describe("signing in", () => {
    it("takes a user's email, however it is typed, with one of their account keys, and nothing else", async () => {
        const user = await newUser("a user");
        const other = await newUser("another user");
        const signIn = (email: string, password: string) => callJson<Me | ErrorResponse>("POST", "/sign-in", null, { email, password });
        const email = user.account.email!;

        const me = (await signIn(` ${email.toUpperCase()} `, user.key.secret)).body as Me;
        expect([me.account.id, me.key.id]).toEqual([user.account.id, user.key.id]);
        for (const password of [other.key.secret, user.client.secret, user.worker.secret, "taiverns_not-a-key"]) expect((await signIn(email, password)).status).toBe(401);
        expect((await signIn(newEmail("nobody"), user.key.secret)).status).toBe(401);

        await expectJson(200, "DELETE", `/accounts/${user.account.id}/keys/${user.key.id}`, adminKey);
        expect((await signIn(email, user.key.secret)).status).toBe(401);
        expect((await signIn(other.account.email!, other.key.secret)).status).toBe(200);
        await expectJson(200, "DELETE", `/accounts/${other.account.id}`, adminKey);
        expect((await signIn(other.account.email!, other.key.secret)).status).toBe(401);
    });

    it("gives each user an email of their own, which they or an admin change", async () => {
        const user = await newUser("a user");
        const other = await newUser("another user");
        const taken = other.account.email!;
        expect((await callJson<ErrorResponse>("POST", "/accounts", adminKey, { name: "a namesake", email: taken.toUpperCase() })).status).toBe(409);
        expect((await callJson<ErrorResponse>("POST", "/accounts", adminKey, { name: "no email" })).status).toBe(400);
        expect((await callJson<ErrorResponse>("POST", "/accounts", adminKey, { name: "a bad email", email: "not an email" })).status).toBe(400);

        const changed = newEmail("changed");
        expect(await expectJson<Account>(200, "PATCH", `/accounts/${user.account.id}`, user.key.secret, { email: changed })).toMatchObject({ email: changed, name: user.account.name });
        expect((await callJson<Me>("POST", "/sign-in", null, { email: changed, password: user.key.secret })).status).toBe(200);
        expect((await expectJson<Account>(200, "PATCH", `/accounts/${user.account.id}`, adminKey, { name: "renamed" })).name).toBe("renamed");
        expect((await callJson<ErrorResponse>("PATCH", `/accounts/${user.account.id}`, user.key.secret, { email: taken })).status).toBe(409);
        expect((await callJson<ErrorResponse>("PATCH", `/accounts/${other.account.id}`, user.key.secret, { name: "mine now" })).status).toBe(403);
    });
});

describe("keeping an admin", () => {
    it("refuses to leave no admin who can sign in, which would let anyone set the server up", async () => {
        const first = await expectJson<Me>(200, "GET", "/me", adminKey);
        const own = `/accounts/${first.account.id}`;
        const refusals = [
            await callJson<ErrorResponse>("PUT", `${own}/role`, adminKey, { role: "user" }),
            await callJson<ErrorResponse>("DELETE", own, adminKey),
            await callJson<ErrorResponse>("DELETE", `${own}/keys/${first.key.id}`, adminKey),
        ];
        expect(refusals.map((refusal) => refusal.status)).toEqual([409, 409, 409]);

        const next = await newUser("the next admin");
        await expectJson(200, "PUT", `/accounts/${next.account.id}/role`, adminKey, { role: "admin" });
        expect((await expectJson<Account>(200, "PUT", `${own}/role`, next.key.secret, { role: "user" })).role).toBe("user");
        expect((await callJson<ErrorResponse>("DELETE", `/accounts/${next.account.id}/keys/${next.key.id}`, next.key.secret)).status).toBe(409);
        expect(await expectJson<SetupStatus>(200, "GET", "/setup", null)).toEqual({ open: false });
    });
});
