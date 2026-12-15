// Setting the server up, signing in with an email and a password or with a provider, and keeping an admin who can sign
// in (CONTEXT.md, decisions 45 and 67).

import type { Account, BeginSignInResponse, ErrorResponse, Key, Me, SetupResponse, SetupStatus, SignedIn, SignInOptions, SignInProvider } from "@taiverns/shared";
import { signInKeyName, signInProviders, verifierMinLength } from "@taiverns/shared";
import { abortAllDurableObjects, reset, runInDurableObject } from "cloudflare:test";
import { env, exports } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import type { KeyRow } from "../src/directory-store";
import { dropColumns } from "../src/sqlite";
import { SqliteDirectoryStore } from "../src/sqlite-directory-store";
import { FakeGitHub, FakeGoogleDrive, FakeOneDrive } from "./fake-accounts";
import { adminKey, callJson, expectJson, newEmail, newUser, newVerifier, origin, signInWith, useDirectoryClock, useSignInFetch } from "./helpers";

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

/** A provider in memory, signing in to an account whose emails are `emails`, each verified or not. */
interface Provider {
    provider: SignInProvider;
    fake: { fetch: (request: Request) => Promise<Response>; signIn(url: string): string };
    /** The account's emails, the first its main one; `verified` false says none of them is verified. */
    emails: (emails: string[], verified?: boolean) => void;
}

function google(): Provider {
    const fake = new FakeGoogleDrive();
    return { provider: "google", fake, emails: ([email], verified = true) => (fake.tokens.identity = { email, email_verified: verified }) };
}

function microsoft(): Provider {
    const fake = new FakeOneDrive();
    return { provider: "microsoft", fake, emails: ([email], verified = true) => (fake.tokens.identity = verified ? { email } : { email, xms_edov: false }) };
}

function gitHub(): Provider {
    const fake = new FakeGitHub();
    return { provider: "github", fake, emails: (emails, verified = true) => (fake.emails = emails.map((email, index) => ({ email, primary: index === 0, verified }))) };
}

const providers = [google, microsoft, gitHub];

/** The browser takes the key its sign-in ended with, with its verifier. */
function takeKey(provider: SignInProvider, verifier: string) {
    return callJson<SignedIn | ErrorResponse>("POST", `/sign-in/${provider}/key`, null, { verifier });
}

describe("signing in with a provider", () => {
    it("offers the providers the server has an app with", async () => {
        expect((await expectJson<SignInOptions>(200, "GET", "/sign-in", null)).providers).toEqual([...signInProviders]);
        expect((await callJson<ErrorResponse>("POST", "/sign-in/myspace", null, { verifier: newVerifier() })).status).toBe(404);
        expect((await callJson<ErrorResponse>("POST", "/sign-in/google", null, { verifier: "v".repeat(verifierMinLength - 1) })).status).toBe(400);
    });

    it.each(providers)("signs in the user whose email the provider verified, with a new account key that says it is the provider's, once", async (make) => {
        const { provider, fake, emails } = make();
        const user = await newUser("a user");
        emails([user.account.email!.toUpperCase()]);
        const verifier = newVerifier();

        const back = await signInWith(provider, fake, verifier);
        expect(back.searchParams.get("signIn")).toBe(provider);
        const signedIn = (await takeKey(provider, verifier)).body as SignedIn;
        expect([signedIn.me.account.id, signedIn.me.key.id, signedIn.key.role, signedIn.key.accountId]).toEqual([user.account.id, signedIn.key.id, "account", user.account.id]);
        expect((await expectJson<Me>(200, "GET", "/me", signedIn.key.secret)).account.id).toBe(user.account.id);
        // The user's keys say which one the provider's sign-in made, and which they made themselves.
        const keys = await expectJson<Key[]>(200, "GET", `/accounts/${user.account.id}/keys`, user.key.secret);
        expect(keys.map((key) => [key.id, key.signedInWith])).toEqual(expect.arrayContaining([[signedIn.key.id, provider], [user.key.id, null]]));
        expect(signedIn.key.signedInWith).toBe(provider);

        expect((await takeKey(provider, verifier)).status).toBe(401);
        await expectJson(200, "DELETE", `/accounts/${user.account.id}/keys/${signedIn.key.id}`, signedIn.key.secret);
        expect((await callJson("GET", "/me", signedIn.key.secret)).status).toBe(401);
    });

    it("signs in with any of a GitHub account's verified emails that a user has", async () => {
        const { provider, fake } = gitHub();
        const user = await newUser("a user");
        (fake as FakeGitHub).emails = [{ email: newEmail("nobody"), primary: true, verified: true }, { email: newEmail("unverified"), primary: false, verified: false }, { email: user.account.email!, primary: false, verified: true }];
        const verifier = newVerifier();
        await signInWith(provider, fake, verifier);
        expect(((await takeKey(provider, verifier)).body as SignedIn).me.account.id).toBe(user.account.id);
    });

    it.each(providers)("refuses an email the provider hasn't verified, nobody's, and a deleted user's", async (make) => {
        const { provider, fake, emails } = make();
        const user = await newUser("a user");
        const deleted = await newUser("a deleted user");
        await expectJson(200, "DELETE", `/accounts/${deleted.account.id}`, adminKey);
        for (const [email, verified] of [[user.account.email!, false], [newEmail("nobody"), true], [deleted.account.email!, true]] as const) {
            emails([email], verified);
            const verifier = newVerifier();
            expect((await signInWith(provider, fake, verifier)).searchParams.get("signIn")).toBe(provider);
            expect((await takeKey(provider, verifier)).status).toBe(401);
        }
    });

    it("refuses an identity token made for another app", async () => {
        const { provider, fake } = google();
        const user = await newUser("a user");
        (fake as FakeGoogleDrive).tokens.identity = { email: user.account.email!, email_verified: true, aud: "another-app" };
        const verifier = newVerifier();
        await signInWith(provider, fake, verifier);
        expect((await takeKey(provider, verifier)).status).toBe(401);
    });

    it("gives the key only to the browser that began the sign-in, once the provider sent it back", async () => {
        const { provider, fake, emails } = google();
        const user = await newUser("a user");
        emails([user.account.email!]);
        const verifier = newVerifier();

        await expectJson(200, "POST", `/sign-in/${provider}`, null, { verifier });
        expect((await takeKey(provider, verifier)).status).toBe(409);
        await signInWith(provider, fake, verifier);
        expect((await takeKey(provider, newVerifier())).status).toBe(401);
        expect((await takeKey("github", verifier)).status).toBe(401);
        expect(((await takeKey(provider, verifier)).body as SignedIn).me.account.id).toBe(user.account.id);
    });

    it("ends a sign-in once, however often the browser comes back with its state", async () => {
        const { provider, fake, emails } = gitHub();
        const user = await newUser("a user");
        emails([user.account.email!]);
        await useSignInFetch(fake.fetch);
        const verifier = newVerifier();
        const { url } = await expectJson<BeginSignInResponse>(200, "POST", `/sign-in/${provider}`, null, { verifier });
        const back = fake.signIn(url);
        const backs = await Promise.all([back, back].map((each) => exports.default.fetch(new Request(each, { redirect: "manual" }))));
        expect(backs.map((each) => new URL(each.headers.get("Location")!).searchParams.get("signIn"))).toEqual([provider, provider]);
        expect(new URL((await exports.default.fetch(new Request(back, { redirect: "manual" }))).headers.get("Location")!).searchParams.get("signIn")).toBe(provider);
        expect(((await takeKey(provider, verifier)).body as SignedIn).me.account.id).toBe(user.account.id);
    });

    it("tells a browser back from a sign-in that is unknown, or more than ten minutes old", async () => {
        const { provider, fake, emails } = google();
        const user = await newUser("a user");
        emails([user.account.email!]);
        const unknown = await exports.default.fetch(new Request(`${origin}/sign-in/${provider}?code=a-code&state=signin_made-up`, { redirect: "manual" }));
        expect([unknown.status, new URL(unknown.headers.get("Location")!).searchParams.has("signInError")]).toEqual([303, true]);

        const clock = await useDirectoryClock();
        const verifier = newVerifier();
        const asked = await expectJson<BeginSignInResponse>(200, "POST", `/sign-in/${provider}`, null, { verifier });
        clock.advance(10 * 60 + 1);
        const back = await exports.default.fetch(new Request(fake.signIn(asked.url), { redirect: "manual" }));
        expect(new URL(back.headers.get("Location")!).searchParams.has("signInError")).toBe(true);
        expect((await takeKey(provider, verifier)).status).toBe(401);
    });

    it("tells the browser why, when the provider didn't sign the user in", async () => {
        const verifier = newVerifier();
        const { url } = await expectJson<BeginSignInResponse>(200, "POST", "/sign-in/github", null, { verifier });
        const state = new URL(url).searchParams.get("state")!;
        const back = await exports.default.fetch(new Request(`${origin}/sign-in/github?${new URLSearchParams({ error: "access_denied", state })}`, { redirect: "manual" }));
        expect(new URL(back.headers.get("Location")!).searchParams.get("signIn")).toBe("github");
        const refusal = await takeKey("github", verifier);
        expect([refusal.status, (refusal.body as ErrorResponse).error.message]).toEqual([401, expect.stringContaining("access_denied")]);
    });

    it("marks the account keys made by signing in with a provider before keys said which, by the name the server gave them", async () => {
        const older = (id: string, name: string): KeyRow => ({ id, accountId: "an-older-account", role: "account", name, poolId: null, hash: `hash-${id}`, createdAt: 1, revokedAt: null, signInProvider: null });
        const keys = [older("signed-in", signInKeyName("github")), older("password", "Password"), older("renamed", "my laptop")];
        const directory = env.DIRECTORY.get(env.DIRECTORY.idFromName("a directory made before keys said their provider"));
        const kept = await runInDurableObject(directory, async (_, state) => {
            const sql = state.storage.sql;
            new SqliteDirectoryStore(sql);
            dropColumns(sql, "keys", ["sign_in_provider"]);
            sql.exec("insert into accounts (id, name, created_at) values (?, ?, ?)", "an-older-account", "a user", 1);
            for (const key of keys) sql.exec("insert into keys (id, account_id, role, name, hash, created_at) values (?, ?, ?, ?, ?, ?)", key.id, key.accountId, key.role, key.name, key.hash, key.createdAt);
            return new SqliteDirectoryStore(sql).listKeys("an-older-account");
        });
        expect(kept.map((key) => [key.id, key.signInProvider])).toEqual(expect.arrayContaining([["signed-in", "github"], ["password", null], ["renamed", null]]));
    });
});
