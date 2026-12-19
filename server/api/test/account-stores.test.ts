// A pool's store in its owner's OneDrive or Google Drive (CONTEXT.md, decision 62): connected once the owner signed in
// there, in a folder of the pool's own, never shown with the account's tokens; files sent and read by links that need
// no key of the server's, as each provider takes them; the access renewed before it ends; and files deleted from it as
// from a bucket. Against the accounts in memory of fake-accounts.ts.

import type { AccountStore, AccountStoreKind, ErrorResponse, PoolStore, UploadResponse } from "@taiverns/shared";
import { keepUnusedSeconds } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { exports } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import type { Env } from "../src/env";
import { BoardError } from "../src/errors";
import type { PoolObject } from "../src/pool-object";
import { SqliteBoardStore } from "../src/sqlite-board-store";
import { StoreProviders } from "../src/store-providers";
import { againMs } from "../src/storage";
import { FakeS3 } from "./fake-s3";
import { FakeGoogleDrive, FakeOneDrive, fakeAccount } from "./fake-accounts";
import { addMember, adminKey, call, callJson, connectStore, expectJson, newUser, origin, poolObject, runAlarm, sha256Of, signInStore, uploadTo, useManualClock, type User } from "./helpers";

type Account = FakeOneDrive | FakeGoogleDrive;

const providers: { kind: AccountStoreKind; make: () => Account; folder: (poolId: string) => string; holds: (account: Account, poolId: string, key: string) => Uint8Array | undefined }[] = [
    { kind: "onedrive", make: () => new FakeOneDrive(), folder: (poolId) => `Apps/tAIverns/${poolId}`, holds: (account, poolId, key) => (account as FakeOneDrive).file(poolId, key) },
    { kind: "googleDrive", make: () => new FakeGoogleDrive(), folder: (poolId) => `tAIverns/${poolId}`, holds: (account, poolId, key) => (account as FakeGoogleDrive).find(poolId, key)[0]?.bytes },
];

function bytes(size: number, seed = 1): Uint8Array {
    return Uint8Array.from({ length: size }, (_, index) => (index * 31 + seed) % 251);
}

/** A peon's read of the file by the store's own link: the server's redirect, not followed. */
function redirectOf(user: User, sha256: string): Promise<Response> {
    return exports.default.fetch(new Request(`${origin}/pools/${user.pool.id}/files/${sha256}?redirect=1`, { headers: { Authorization: `Bearer ${user.worker.secret}` }, redirect: "manual" }));
}

/** Every token the account in memory gave out. */
function tokensOf(account: Account): string[] {
    return [...account.tokens.accessTokens.keys(), ...account.tokens.refreshTokens];
}

describe.each(providers)("a pool's store in $kind", ({ kind, make, folder, holds }) => {
    async function connected(user: User): Promise<Account> {
        const account = make();
        const landed = await signInStore(user, kind, account);
        expect([landed.searchParams.get("store"), landed.hash]).toEqual(["connected", `#/pools/${user.pool.id}/storage`]);
        return account;
    }

    it("connects once its owner signed in, in a folder of the pool's own, and shows it without the account's tokens", async () => {
        const user = await newUser();
        const account = await connected(user);
        const asked = account.tokens.lastAuthorize!;
        expect([asked.searchParams.get("redirect_uri"), asked.searchParams.get("state")?.startsWith(`${user.pool.id}.`)]).toEqual([`${origin}/oauth/${kind}`, true]);

        const shown = await expectJson<AccountStore>(200, "GET", `/pools/${user.pool.id}/store`, user.key.secret);
        expect([shown.kind, shown.account, shown.folder]).toEqual([kind, fakeAccount, folder(user.pool.id)]);
        for (const token of tokensOf(account)) expect(JSON.stringify(shown)).not.toContain(token);
        // The file it checked the folder with is gone again.
        const files = account instanceof FakeOneDrive ? [...account.files.keys()] : [...account.files.values()].filter((file) => !file.folder);
        expect(files).toEqual([]);
    });

    it("takes a file by a link with no key, and hands it back by one that needs none of the server's", async () => {
        const user = await newUser();
        const account = await connected(user);
        const body = bytes(1000);
        const sha256 = await sha256Of(body);
        const asked = await expectJson<UploadResponse>(200, "POST", `/pools/${user.pool.id}/files`, user.client.secret, { sha256, size: body.length });
        expect([asked.upload?.etags, asked.upload?.parts.length, Object.keys(asked.upload!.parts[0]!.headers).some((name) => name.toLowerCase() === "authorization")]).toEqual([false, 1, false]);
        await uploadTo(user, body);
        expect(holds(account, user.pool.id, `files/${sha256}`)).toEqual(body);

        const redirect = await redirectOf(user, sha256);
        const link = redirect.headers.get("Location")!;
        expect([redirect.status, new URL(link).origin]).toEqual([302, account.origin]);
        expect(new Uint8Array(await (await fetch(link)).arrayBuffer())).toEqual(body);

        const through = await call("GET", `/pools/${user.pool.id}/files/${sha256}`, user.worker.secret, undefined, { Range: "bytes=10-19" });
        expect([through.status, [...new Uint8Array(await through.arrayBuffer())]]).toEqual([206, [...body.slice(10, 20)]]);
    });

    it("looks a file up again when the provider's gateway times out for a moment", async () => {
        const user = await newUser();
        const account = await connected(user);
        const body = bytes(1000);
        const sha256 = await uploadTo(user, body);

        account.gatewayTimeouts = 1;
        const read = await call("GET", `/pools/${user.pool.id}/files/${sha256}`, user.worker.secret);
        expect([read.status, account.gatewayTimeouts, new Uint8Array(await read.arrayBuffer())]).toEqual([200, 0, body]);
    });

    it("takes a big file as its provider does: OneDrive's in parts, in order, Google Drive's in one request", async () => {
        const user = await newUser();
        const account = await connected(user);
        const body = bytes(11 * 1024 * 1024, 7);
        const sha256 = await sha256Of(body);
        const { upload } = await expectJson<UploadResponse>(200, "POST", `/pools/${user.pool.id}/files`, user.client.secret, { sha256, size: body.length });
        const sent = [];
        for (const part of upload!.parts) {
            const response = await fetch(new Request(part.url, { method: part.method, headers: part.headers, body: body.slice(part.offset, part.offset + part.length) }));
            expect(response.ok, await response.clone().text()).toBe(true);
            sent.push({ partNumber: sent.length + 1, etag: response.headers.get("ETag") ?? "" });
        }
        const completed = await exports.default.fetch(new Request(upload!.complete!.url, { method: "POST", headers: { "Content-Type": "application/json", ...upload!.complete!.headers }, body: JSON.stringify({ parts: sent }) }));
        expect(completed.status, await completed.clone().text()).toBe(201);
        expect(upload!.parts.length > 1).toBe(kind === "onedrive");
        if (kind === "onedrive") { for (const part of upload!.parts.slice(0, -1)) expect(part.length % (320 * 1024)).toBe(0); }
        expect(holds(account, user.pool.id, `files/${sha256}`)).toEqual(body);
    });

    it("renews its access before it ends, and says to connect again once the provider refuses", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const account = make();
        account.now = () => clock.now();
        await signInStore(user, kind, account);
        const sha256 = await uploadTo(user, bytes(100));
        const renewals = () => account.requests.filter((request) => request.method === "POST" && request.url.pathname.endsWith("/token")).length;

        const before = renewals();
        clock.advance(account.tokens.lifetimeSeconds - 5 * 60);
        const renewed = await redirectOf(user, sha256);
        expect([renewed.status, renewals()]).toEqual([302, before + 1]);
        expect((await fetch(renewed.headers.get("Location")!)).ok).toBe(true);

        account.tokens.refuseRenewal = true;
        clock.advance(account.tokens.lifetimeSeconds);
        const refused = (await (await redirectOf(user, sha256)).json()) as ErrorResponse;
        expect([refused.error.code, refused.error.message.includes("connecting the store again")]).toEqual(["storeUnreachable", true]);
        // Its owner still sees it, to disconnect it or connect again.
        expect((await expectJson<PoolStore>(200, "GET", `/pools/${user.pool.id}/store`, user.key.secret)).kind).toBe(kind);
    });

    it("has the files nothing names deleted from it, as a bucket has", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const account = make();
        account.now = () => clock.now();
        await signInStore(user, kind, account);
        const sha256 = await uploadTo(user, bytes(100, 3));
        await runAlarm(user.pool.id);
        clock.advance(Math.max(keepUnusedSeconds, 24 * 60 * 60) + 1);
        await runAlarm(user.pool.id);
        expect(holds(account, user.pool.id, `files/${sha256}`)).toBeUndefined();
        expect((await call("HEAD", `/pools/${user.pool.id}/files/${sha256}`, user.worker.secret)).status).toBe(410);
    });
});

describe("a pool's store in Google Drive", () => {
    it("has the folders its files go in made once, so that two first uploads at once share one", async () => {
        const user = await newUser();
        const account = new FakeGoogleDrive();
        await signInStore(user, "googleDrive", account);
        const sha256s = await Promise.all([bytes(100, 1), bytes(100, 2)].map((body) => uploadTo(user, body)));
        const foldersNamed = (name: string) => [...account.files.values()].filter((file) => file.folder && file.name === name).length;
        expect([foldersNamed("files"), foldersNamed("uploads"), foldersNamed("claims")]).toEqual([1, 1, 1]);
        for (const sha256 of sha256s) expect(account.find(user.pool.id, `files/${sha256}`)).toHaveLength(1);
    });

    it("has fewer files deleted a wake, since each delete takes two requests", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const account = new FakeGoogleDrive();
        account.now = () => clock.now();
        await signInStore(user, "googleDrive", account);
        const sha256s: string[] = [];
        for (let seed = 0; seed < 14; seed++) sha256s.push(await uploadTo(user, bytes(10, seed)));
        await runAlarm(user.pool.id);
        clock.advance(Math.max(keepUnusedSeconds, 24 * 60 * 60) + 1);
        await runAlarm(user.pool.id);
        const kept = () => sha256s.filter((sha256) => account.find(user.pool.id, `files/${sha256}`).length > 0).length;
        expect(kept()).toBe(14 - 12);
        clock.advance(againMs / 1000);
        await runAlarm(user.pool.id);
        expect(kept()).toBe(0);
    });
});

describe("signing in to an account for a pool's store", () => {
    it("tells a browser that comes back twice with one state how the first time went, and redeems its code once", async () => {
        const user = await newUser();
        const account = new FakeOneDrive();
        await signInStore(user, "onedrive", account);
        const callback = new URL(account.signIn((await expectJson<{ url: string }>(200, "POST", `/pools/${user.pool.id}/store/authorize`, user.key.secret, { kind: "onedrive" })).url));
        const follow = async (url: URL) => new URL((await exports.default.fetch(new Request(url, { redirect: "manual" }))).headers.get("Location")!);
        const redeemed = () => account.requests.filter((request) => request.method === "POST" && request.url.pathname.endsWith("/token")).length;
        const before = redeemed();

        // Twice at once, as a double click on Accept sends it, and once more later.
        const outcomes = [...(await Promise.all([follow(callback), follow(callback)])), await follow(callback)];
        expect(outcomes.map((landed) => landed.searchParams.get("store"))).toEqual(["connected", "connected", "connected"]);
        expect(redeemed()).toBe(before + 1);

        const declined = new URL(callback);
        declined.searchParams.delete("code");
        declined.searchParams.set("error", "access_denied");
        declined.searchParams.set("state", new URL((await expectJson<{ url: string }>(200, "POST", `/pools/${user.pool.id}/store/authorize`, user.key.secret, { kind: "onedrive" })).url).searchParams.get("state")!);
        expect([(await follow(declined)).searchParams.get("storeError"), (await follow(declined)).searchParams.get("storeError")]).toEqual([expect.stringContaining("access_denied"), expect.stringContaining("access_denied")]);
    });

    it("is refused for a state that is unknown or expired, and when the owner said no", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const account = new FakeOneDrive();
        account.now = () => clock.now();
        await signInStore(user, "onedrive", account);
        const callback = new URL(account.signIn((await expectJson<{ url: string }>(200, "POST", `/pools/${user.pool.id}/store/authorize`, user.key.secret, { kind: "onedrive" })).url));
        const follow = async (url: URL) => new URL((await exports.default.fetch(new Request(url, { redirect: "manual" }))).headers.get("Location")!);

        clock.advance(11 * 60);
        expect((await follow(callback)).searchParams.get("storeError")).toContain("more than ten minutes old");
        const madeUp = new URL(callback);
        madeUp.searchParams.set("state", `${user.pool.id}.signin_madeup`);
        expect((await follow(madeUp)).searchParams.get("storeError")).toContain("unknown");
        const noPool = new URL(callback);
        noPool.searchParams.set("state", "no-such-pool.signin_madeup");
        expect([(await follow(noPool)).hash, (await follow(noPool)).searchParams.has("storeError")]).toEqual(["#/", true]);

        const declined = new URL(callback);
        declined.searchParams.delete("code");
        declined.searchParams.set("error", "access_denied");
        declined.searchParams.set("error_description", "The user declined.");
        declined.searchParams.set("state", new URL((await expectJson<{ url: string }>(200, "POST", `/pools/${user.pool.id}/store/authorize`, user.key.secret, { kind: "onedrive" })).url).searchParams.get("state")!);
        expect((await follow(declined)).searchParams.get("storeError")).toContain("The user declined.");
    });

    it("is begun by the owner's own account key, or an admin", async () => {
        const owner = await newUser("the owner");
        const fellow = await newUser("a member");
        await addMember(owner, owner.pool.id, fellow);
        const authorize = `/pools/${owner.pool.id}/store/authorize`;
        for (const key of [owner.client.secret, owner.worker.secret, fellow.key.secret]) expect((await callJson<ErrorResponse>("POST", authorize, key, { kind: "googleDrive" })).status).toBe(403);
        await expectJson(200, "POST", authorize, adminKey, { kind: "googleDrive" });
        expect((await callJson<ErrorResponse>("POST", authorize, owner.key.secret, { kind: "dropbox" })).body.error.code).toBe("invalid");
    });

    it("is refused for a provider the server has no app with", () => {
        const stores = new StoreProviders({} as Env, fetch, () => Date.now());
        for (const kind of ["onedrive", "googleDrive"] as const) {
            let refusal: unknown = null;
            try {
                stores.authorizeUrl(kind, `${origin}/oauth/${kind}`, "a state");
            } catch (error) {
                refusal = error;
            }
            expect([kind, refusal instanceof BoardError ? refusal.code : refusal]).toEqual([kind, "storeNotOffered"]);
        }
    });

    it("connects in place of a bucket, whose mark leaves it", async () => {
        const user = await newUser();
        const bucket = await connectStore(user);
        await uploadTo(user, bytes(10));
        await runAlarm(user.pool.id);
        expect([...bucket.objects.keys()].some((key) => key.startsWith("taiverns/claims/"))).toBe(true);
        await signInStore(user, "googleDrive", new FakeGoogleDrive());
        expect([...bucket.objects.keys()].some((key) => key.startsWith("taiverns/claims/"))).toBe(false);
    });
});

describe("a board made when a store could only be a bucket", () => {
    it("keeps its bucket", async () => {
        const user = await newUser();
        const fake: FakeS3 = await connectStore(user);
        const before = await expectJson<PoolStore>(200, "GET", `/pools/${user.pool.id}/store`, user.key.secret);
        await runInDurableObject(poolObject(user.pool.id), (_: PoolObject, state: DurableObjectState) => {
            const sql = state.storage.sql;
            sql.exec("drop table file_store");
            sql.exec("create table file_store (id integer primary key check (id = 1), endpoint text not null, bucket text not null, access_key_id text not null, secret_access_key text not null, region text not null, connected_at integer not null)");
            const { endpoint, bucket, accessKeyId, secretAccessKey, region } = fake.credentials;
            sql.exec("insert into file_store values (1, ?, ?, ?, ?, ?, ?)", endpoint, bucket, accessKeyId, secretAccessKey, region, Date.parse(before.connectedAt));
            new SqliteBoardStore(sql);
        });
        expect(await expectJson<PoolStore>(200, "GET", `/pools/${user.pool.id}/store`, user.key.secret)).toEqual(before);
        await uploadTo(user, bytes(50));
    });
});
