// How a machine gets a worker key of its own, with no key copied to it: a one-time join link, or pairing (CONTEXT.md,
// decision 38).

import type { CreatedJoinLink, ErrorResponse, JoinLink, Key, NewPairing, Pairing, PairingStatus, WorkerKey } from "@taiverns/shared";
import { closeCodes, joinLinkSeconds, pairingSeconds } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import type { DirectoryObject } from "../src/directory-object";
import { pairingsPerAddress } from "../src/directory";
import { SqliteDirectoryStore } from "../src/sqlite-directory-store";
import { addMember, adminKey, call, callJson, expectJson, joinPool, ManualClock, newKey, newPool, newUser, TestWorker, type User } from "./helpers";

/** The directory's clock, moved by hand. */
async function useDirectoryClock(): Promise<ManualClock> {
    const clock = new ManualClock(Date.UTC(2100, 0, 1));
    await runInDurableObject(env.DIRECTORY.get(env.DIRECTORY.idFromName("directory")), (instance: DirectoryObject) => {
        instance.clock = clock;
    });
    return clock;
}

function makeLink(user: User, poolId = user.pool.id, key = user.key.secret): Promise<CreatedJoinLink> {
    return expectJson<CreatedJoinLink>(201, "POST", `/pools/${poolId}/join-links`, key);
}

function useLink(code: string, machine: string): Promise<Response> {
    return call("POST", "/join-links/use", null, { code, machine });
}

function startPairing(machine: string, address = "192.0.2.1"): Promise<Response> {
    return call("POST", "/pairings", null, { machine }, { "CF-Connecting-IP": address });
}

async function pair(machine: string): Promise<NewPairing> {
    const response = await startPairing(machine);
    expect(response.status, await response.clone().text()).toBe(201);
    return (await response.json()) as NewPairing;
}

function status(pairing: NewPairing, secret = pairing.secret): Promise<{ status: number; body: PairingStatus | ErrorResponse }> {
    return callJson<PairingStatus | ErrorResponse>("GET", `/pairings/${pairing.id}`, secret);
}

/** Connects with the key, and says whether the pool took it. */
async function connects(poolId: string, key: string): Promise<boolean> {
    const response = await call("GET", `/pools/${poolId}/workers/connect`, key, undefined, { Upgrade: "websocket" });
    response.webSocket?.accept();
    response.webSocket?.close(1000, "The test is done.");
    return response.status === 101;
}

describe("join links", () => {
    it("give a machine a worker key once, named after it, in the owner's account, to serve the pool", async () => {
        const owner = await newUser("the owner");
        const link = await makeLink(owner);
        const machine = "the attic PC";

        const used = await useLink(link.code, machine);
        expect(used.status).toBe(201);
        const joined = (await used.json()) as WorkerKey;
        expect([joined.key.role, joined.key.accountId, joined.key.name, joined.pools]).toEqual(["worker", owner.account.id, machine, [owner.pool.id]]);
        const worker = await TestWorker.start(owner.pool.id, joined.key.secret);
        worker.close();

        expect((await useLink(link.code, "another machine")).status).toBe(404);
        const listed = await expectJson<JoinLink[]>(200, "GET", `/pools/${owner.pool.id}/join-links`, owner.key.secret);
        const { code: _, ...shown } = link;
        expect(listed).toEqual([{ ...shown, usedAt: joined.key.createdAt, machine, keyId: joined.key.id }]);
        expect(JSON.stringify(listed)).not.toContain(link.code);
    });

    it("work until they expire, unless revoked first", async () => {
        const owner = await newUser();
        const clock = await useDirectoryClock();
        const [early, late, revoked] = [await makeLink(owner), await makeLink(owner), await makeLink(owner)];
        expect(new Date(early.expiresAt).getTime() - new Date(early.createdAt).getTime()).toBe(joinLinkSeconds * 1000);

        await expectJson<JoinLink>(200, "DELETE", `/pools/${owner.pool.id}/join-links/${revoked.id}`, owner.key.secret);
        expect((await useLink(revoked.code, "a machine")).status).toBe(404);
        clock.advance(joinLinkSeconds - 1);
        expect((await useLink(early.code, "a machine")).status).toBe(201);
        clock.advance(1);
        expect((await useLink(late.code, "a machine")).status).toBe(404);
        expect((await expectJson<JoinLink[]>(200, "GET", `/pools/${owner.pool.id}/join-links`, owner.key.secret)).map((link) => link.id)).toEqual([early.id]);
    });

    it("are made and seen by the pool's owner, or an admin for the owner, and nobody else", async () => {
        const owner = await newUser("the owner");
        const member = await newUser("a member");
        await addMember(owner, owner.pool.id, member);
        const outsider = await newUser("an outsider");
        const joinLinks = `/pools/${owner.pool.id}/join-links`;

        for (const key of [member.key.secret, owner.worker.secret, owner.client.secret]) {
            for (const method of ["POST", "GET"]) expect([method, (await call(method, joinLinks, key)).status]).toEqual([method, 403]);
        }
        expect((await call("POST", joinLinks, outsider.key.secret)).status).toBe(404);
        const byAdmin = await makeLink(owner, owner.pool.id, adminKey);
        const joined = (await (await useLink(byAdmin.code, "a machine")).json()) as WorkerKey;
        expect(joined.key.accountId).toBe(owner.account.id);
        expect((await call("DELETE", `${joinLinks}/${byAdmin.id}`, member.key.secret)).status).toBe(403);
    });
});

describe("pairing", () => {
    it("gives the machine a worker key once a user approves its code, for the pools they pick among those they belong to", async () => {
        const owner = await newUser("the owner");
        const second = await newPool(owner.key.secret, "a second pool");
        const friend = await newUser("a friend");
        await addMember(friend, friend.pool.id, owner);
        const machine = "the rented GPU";
        const pairing = await pair(machine);
        expect((await status(pairing)).body).toEqual({ state: "waiting", expiresAt: pairing.expiresAt });

        // The user types the code as they please: in lowercase, without its dash.
        const typed = pairing.code.toLowerCase().replace("-", "");
        const found = await expectJson<Pairing>(200, "POST", "/pairings/find", owner.key.secret, { code: typed });
        expect([found.machine, found.pools]).toEqual([machine, null]);
        const pools = [owner.pool.id, second.id, friend.pool.id];
        const approved = await expectJson<Pairing>(200, "POST", "/pairings/approve", owner.key.secret, { code: typed, pools });
        expect(approved.pools).toEqual(pools);

        const given = await status(pairing);
        expect(given.status).toBe(200);
        const key = given.body as Extract<PairingStatus, { state: "approved" }>;
        expect([key.state, key.key.role, key.key.accountId, key.key.name, key.pools]).toEqual(["approved", "worker", owner.account.id, machine, pools]);
        for (const poolId of pools) expect(await connects(poolId, key.key.secret)).toBe(true);
        expect((await status(pairing)).status).toBe(404);
        expect((await call("POST", "/pairings/find", owner.key.secret, { code: typed })).status).toBe(404);
    });

    it("answers only the secret it gave, and is approved only once, by an account key, for pools that account belongs to", async () => {
        const owner = await newUser("the owner");
        const other = await newUser("another user");
        const pairing = await pair("a machine");
        const approve = (key: string, pools: string[]) => call("POST", "/pairings/approve", key, { code: pairing.code, pools });

        expect((await status(pairing, `${pairing.secret}x`)).status).toBe(404);
        expect((await status(pairing, owner.key.secret)).status).toBe(404);
        expect((await approve(owner.key.secret, [other.pool.id])).status).toBe(404);
        expect((await approve(owner.key.secret, [])).status).toBe(400);
        for (const key of [owner.worker.secret, owner.client.secret]) expect((await approve(key, [owner.pool.id])).status).toBe(403);
        expect((await call("POST", "/pairings/find", owner.worker.secret, { code: pairing.code })).status).toBe(403);
        expect((await approve(owner.key.secret, [owner.pool.id])).status).toBe(200);
        expect((await approve(other.key.secret, [other.pool.id])).status).toBe(409);
        expect(((await status(pairing)).body as Extract<PairingStatus, { state: "approved" }>).key.accountId).toBe(owner.account.id);
    });

    it("expires unapproved after its time", async () => {
        const owner = await newUser();
        const clock = await useDirectoryClock();
        const pairing = await pair("a machine");
        expect(new Date(pairing.expiresAt).getTime() - clock.now()).toBe(pairingSeconds * 1000);
        clock.advance(pairingSeconds);
        expect((await call("POST", "/pairings/approve", owner.key.secret, { code: pairing.code, pools: [owner.pool.id] })).status).toBe(404);
        expect((await status(pairing)).body).toEqual({ state: "expired" });
        expect((await status(pairing)).status).toBe(404);
    });

    it("puts the machine in place of one of the approver's peons, whose key keeps its id, name and pools with a new secret, while the old one stops working", async () => {
        const owner = await newUser("the owner");
        const second = await newPool(owner.key.secret, "a second pool");
        await joinPool(owner, second.id, owner.worker.id);
        const old = await TestWorker.start(owner.pool.id, owner.worker.secret);
        const pairing = await pair("the same machine, at the server's new address");

        const approved = await expectJson<Pairing>(200, "POST", "/pairings/approve", owner.key.secret, { code: pairing.code, replaces: owner.worker.id });
        expect(approved.replaces).toBe(owner.worker.id);
        const given = (await status(pairing)).body as Extract<PairingStatus, { state: "approved" }>;
        expect([given.state, given.key.id, given.key.name, given.pools]).toEqual(["approved", owner.worker.id, owner.worker.name, [owner.pool.id, second.id]]);
        expect(given.key.secret).not.toBe(owner.worker.secret);

        expect((await old.closed).code).toBe(closeCodes.removed);
        expect(await connects(owner.pool.id, owner.worker.secret)).toBe(false);
        for (const poolId of given.pools) expect(await connects(poolId, given.key.secret)).toBe(true);
        const keys = await expectJson<Key[]>(200, "GET", `/accounts/${owner.account.id}/keys`, owner.key.secret);
        expect(keys.filter((key) => key.role === "worker").map((key) => key.id)).toEqual([owner.worker.id]);
    });

    it("puts a machine only in place of a peon key of the approver's own that isn't revoked, and with no pools of its own", async () => {
        const owner = await newUser("the owner");
        const other = await newUser("another user");
        const revoked = await newKey(owner.account.id, "worker", "a revoked peon", owner.pool.id);
        await expectJson<Key>(200, "DELETE", `/accounts/${owner.account.id}/keys/${revoked.id}`, owner.key.secret);
        const pairing = await pair("a machine");
        const approve = (approval: object) => call("POST", "/pairings/approve", owner.key.secret, { code: pairing.code, ...approval });

        for (const key of [other.worker, owner.client, owner.key, revoked]) expect([key.name, (await approve({ replaces: key.id })).status]).toEqual([key.name, 404]);
        expect((await approve({ replaces: owner.worker.id, pools: [owner.pool.id] })).status).toBe(400);
        expect((await approve({})).status).toBe(400);
        expect((await status(pairing)).body).toEqual({ state: "waiting", expiresAt: pairing.expiresAt });
    });

    it("expires when the peon whose place the machine was to take is revoked before the machine gets its key", async () => {
        const owner = await newUser("the owner");
        const pairing = await pair("a machine");
        await expectJson<Pairing>(200, "POST", "/pairings/approve", owner.key.secret, { code: pairing.code, replaces: owner.worker.id });
        await expectJson<Key>(200, "DELETE", `/accounts/${owner.account.id}/keys/${owner.worker.id}`, owner.key.secret);

        expect((await status(pairing)).body).toEqual({ state: "expired" });
        expect(await connects(owner.pool.id, owner.worker.secret)).toBe(false);
    });

    it("waits on in a directory made before a machine could take a peon's place, and can then take one", async () => {
        const owner = await newUser("the owner");
        const pairing = await pair("a machine");
        await runInDurableObject(env.DIRECTORY.get(env.DIRECTORY.idFromName("directory")), (_: DirectoryObject, state: DurableObjectState) => {
            const sql = state.storage.sql;
            sql.exec("alter table pairings rename to newer_pairings");
            sql.exec("create table pairings (id text primary key, code_hash text not null unique, secret_hash text not null, machine text not null, address text, seen_from text, created_at integer not null, expires_at integer not null, approved_at integer, account_id text references accounts(id), pool_ids text)");
            sql.exec("insert into pairings select id, code_hash, secret_hash, machine, address, seen_from, created_at, expires_at, approved_at, account_id, pool_ids from newer_pairings");
            sql.exec("drop table newer_pairings");
            new SqliteDirectoryStore(sql);
        });

        await expectJson<Pairing>(200, "POST", "/pairings/approve", owner.key.secret, { code: pairing.code, replaces: owner.worker.id });
        expect(((await status(pairing)).body as Extract<PairingStatus, { state: "approved" }>).key.id).toBe(owner.worker.id);
    });

    it("lets only so many machines wait from one address, and gives each its own code", async () => {
        const waiting: NewPairing[] = [];
        for (let index = 0; index < pairingsPerAddress; index++) waiting.push(await pair(`machine ${index}`));
        expect(new Set(waiting.map((pairing) => pairing.code)).size).toBe(waiting.length);
        expect((await startPairing("one too many")).status).toBe(429);
        expect((await startPairing("from elsewhere", "192.0.2.2")).status).toBe(201);
    });
});
