// The directory's Durable Object: one for the whole server. It holds the Directory, gives it SQLite storage, answers the
// account and pool routes, and authorizes every call that reaches a pool for the Cloudflare Worker.
//
//   GET    /me                                    any key: who it is
//   POST   /accounts                              admin
//   GET    /accounts                              admin
//   POST   /accounts/{id}/keys                    admin, or the account's own account key
//   GET    /accounts/{id}/keys                    admin, or the account's own account key
//   DELETE /accounts/{id}/keys/{keyId}            admin, or the account's own account key
//   POST   /pools                                 account key (opens it for its account), admin (names the owner)
//   GET    /pools                                 any key: the pools its account belongs to and the public ones; all for an admin
//   GET    /pools/{pool}                          any key of a member, or any key for a public pool
//   GET    /pools/{pool}/members                  any key of a member
//   GET    /pools/{pool}/keys                     any key of a member: the pool's quest givers and its members' workers
//   POST   /pools/{pool}/members                  the owner's account key, admin
//   DELETE /pools/{pool}/members/{accountId}      the owner's account key, admin
//   POST   /pools/{pool}/join                     account key, for a public pool

import { DurableObject } from "cloudflare:workers";
import type { Principal } from "./auth";
import { bearer } from "./auth";
import { type Clock, systemClock } from "./board";
import { type Authorization, Directory, type PoolBoards } from "./directory";
import type { Env } from "./env";
import { errorResponse, json, refusal } from "./errors";
import { SqliteDirectoryStore } from "./sqlite-directory-store";
import { parseAddMember, parseCreateAccount, parseCreateKey, parseCreatePool, readJson } from "./validate";

export class DirectoryObject extends DurableObject<Env> {
    /** The directory's clock. Tests swap it for one they move by hand. */
    clock: Clock = systemClock;
    private readonly directory: Directory;

    constructor(ctx: DurableObjectState, env: Env) {
        super(ctx, env);
        const boards: PoolBoards = { closeWorkers: (poolId, workerIds, reason) => env.POOLS.get(env.POOLS.idFromName(poolId)).closeWorkers(workerIds, reason) };
        this.directory = new Directory(new SqliteDirectoryStore(ctx.storage.sql), { now: () => this.clock.now() }, boards, { adminKey: env.ADMIN_KEY ?? null });
    }

    override async fetch(request: Request): Promise<Response> {
        try {
            const principal = await this.directory.authenticate(bearer(request));
            if (principal === null) return errorResponse("unauthorized", "Send a key the server knows as Authorization: Bearer <key>.");
            return await this.route(request, principal);
        } catch (error) {
            return refusal(error);
        }
    }

    /** Whether a key may reach a pool's jobs, files and workers' connections; the Cloudflare Worker asks before it passes a call on. */
    async authorize(secret: string | null, poolId: string): Promise<Authorization> {
        return this.directory.authorize(secret, poolId);
    }

    /** Whether a pool exists; the Cloudflare Worker asks before it lets an upload link, which carries no key, reach the pool's board. */
    async poolExists(poolId: string): Promise<boolean> {
        return this.directory.poolExists(poolId);
    }

    private async route(request: Request, principal: Principal): Promise<Response> {
        const method = request.method;
        const [collection, id, part, partId, ...rest] = new URL(request.url).pathname.split("/").filter((segment) => segment !== "").map(decodeURIComponent);
        if (rest.length > 0) return notFound(request);

        if (collection === "me" && id === undefined && method === "GET") return json(await this.directory.me(principal));

        if (collection === "accounts") {
            if (id === undefined && part === undefined) {
                if (method === "POST") return json(await this.directory.createAccount(principal, parseCreateAccount(await readJson(request)).name), 201);
                if (method === "GET") return json(await this.directory.listAccounts(principal));
            }
            if (id !== undefined && part === "keys") {
                if (partId === undefined && method === "POST") return json(await this.directory.createKey(principal, id, parseCreateKey(await readJson(request))), 201);
                if (partId === undefined && method === "GET") return json(await this.directory.listKeys(principal, id));
                if (partId !== undefined && method === "DELETE") return json(await this.directory.revokeKey(principal, id, partId));
            }
        }

        if (collection === "pools") {
            if (id === undefined) {
                if (method === "POST") return json(await this.directory.createPool(principal, parseCreatePool(await readJson(request))), 201);
                if (method === "GET") return json(await this.directory.listPools(principal));
            }
            if (id !== undefined && part === undefined && method === "GET") return json(await this.directory.getPool(principal, id));
            if (id !== undefined && part === "members") {
                if (partId === undefined && method === "GET") return json(await this.directory.listMembers(principal, id));
                if (partId === undefined && method === "POST") return json(await this.directory.addMember(principal, id, parseAddMember(await readJson(request)).accountId));
                if (partId !== undefined && method === "DELETE") return json(await this.directory.removeMember(principal, id, partId));
            }
            if (id !== undefined && part === "keys" && partId === undefined && method === "GET") return json(await this.directory.listPoolKeys(principal, id));
            if (id !== undefined && part === "join" && partId === undefined && method === "POST") return json(await this.directory.join(principal, id));
        }

        return notFound(request);
    }
}

function notFound(request: Request): Response {
    return errorResponse("notFound", `There is no ${request.method} ${new URL(request.url).pathname}.`);
}
