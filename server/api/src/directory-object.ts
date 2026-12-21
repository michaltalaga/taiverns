// The directory's Durable Object: one for the whole server. It holds the Directory, gives it SQLite storage, answers the
// account and pool routes, and authorizes every call that reaches a pool for the Cloudflare Worker.
//
//   GET    /setup                                 no key: whether the server waits for its first admin
//   POST   /setup                                 no key, while it waits: whoever sends it first is the first admin
//   POST   /sign-in                               no key: a user's email, and one of their account keys as the password
//   GET    /sign-in                               no key: the providers users also sign in with (CONTEXT.md, decision 67)
//   POST   /sign-in/{provider}                    no key: where to send the browser to sign in there, with its verifier
//   POST   /sign-in/{provider}/key                no key: the browser's verifier, for a new account key of the user's, once
//   GET    /me                                    any key: who it is
//
// "admin" is the account key of a user whose role is admin.
//
//   POST   /accounts                              admin
//   GET    /accounts                              admin: deleted users too
//   PATCH  /accounts/{id}                         admin, or the account's own account key: its name or email
//   PUT    /accounts/{id}/role                    admin: makes a user an admin, or an admin a user again
//   DELETE /accounts/{id}                         admin, or the account's own account key: deletes the user, to be restored
//   POST   /accounts/{id}/restore                 admin
//   POST   /accounts/{id}/keys                    admin, or the account's own account key
//   GET    /accounts/{id}/keys                    admin, or the account's own account key
//   DELETE /accounts/{id}/keys/{keyId}            admin, or the account's own account key; with ?runsTo={keyId}, what a worker key's worker ran goes to another of the account's
//   POST   /pools                                 account key (opens it for its account), admin (may name another owner)
//   GET    /pools                                 any key: the pools its account belongs to and the public ones; all for an admin
//   GET    /pools/{pool}                          any key of a member, or any key for a public pool
//   GET    /pools/{pool}/members                  any key of a member
//   GET    /pools/{pool}/keys                     any key of a member: the pool's quest givers and its members' workers, and which joined it
//   PUT    /pools/{pool}/keys/{keyId}             the worker key's own account key, admin: it joins the pool its account belongs to
//   DELETE /pools/{pool}/keys/{keyId}             the worker key's own account key, the pool's owner, admin: it leaves the pool
//   POST   /pools/{pool}/members                  the owner's account key, admin
//   DELETE /pools/{pool}/members/{accountId}      the owner's account key, admin
//   POST   /pools/{pool}/join                     account key, for a public pool
//   POST   /pools/{pool}/join-links               the owner's account key, admin: a one-time link that gives a machine a worker key
//   GET    /pools/{pool}/join-links               the owner's account key, admin
//   DELETE /pools/{pool}/join-links/{id}          the owner's account key, admin
//   POST   /join-links/use                        no key: the code trades, once, for a worker key
//   POST   /pairings                              no key: a machine asks to be paired, and gets a code to show
//   GET    /pairings/{id}                         the pairing's secret, not a key: waiting, approved with the worker key (once), or expired
//   POST   /pairings/find                         account key: the machine that shows a code
//   POST   /pairings/approve                      account key: its worker key goes into the account, for pools it belongs to, or is one of the account's peon keys, renewed

import type { BeginSignInResponse, SignInOptions, SignInProvider } from "@taiverns/shared";
import { signInProviders } from "@taiverns/shared";
import { DurableObject } from "cloudflare:workers";
import type { Principal } from "./auth";
import { bearer } from "./auth";
import { type Clock, systemClock } from "./board";
import { type Authorization, Directory, type PoolBoards } from "./directory";
import type { Env } from "./env";
import { BoardError, errorResponse, json, refusal } from "./errors";
import type { FetchLike } from "./s3-store";
import { SignInProviders } from "./sign-in-providers";
import { SqliteDirectoryStore } from "./sqlite-directory-store";
import { parseAddMember, parseApprovePairing, parseCreateAccount, parseCreateKey, parseCreatePool, parseFindPairing, parsePairingRequest, parseSetAccountRole, parseSetup, parseSignIn, parseSignInVerifier, parseUpdateAccount, parseUseJoinLink, readJson } from "./validate";

export class DirectoryObject extends DurableObject<Env> {
    /** The directory's clock. Tests swap it for one they move by hand. */
    clock: Clock = systemClock;
    /** How the directory reaches the providers users sign in with. Tests swap it for fake ones. */
    fetcher: FetchLike = (request) => fetch(request);
    private readonly directory: Directory;
    private readonly signIns: SignInProviders;
    /** The sign-ins whose browsers are back and being ended, by their state. */
    private readonly signInsBack = new Map<string, Promise<boolean>>();

    constructor(ctx: DurableObjectState, env: Env) {
        super(ctx, env);
        const boards: PoolBoards = {
            closeConnections: (poolId, keyIds, reason) => env.POOLS.get(env.POOLS.idFromName(poolId)).closeConnections(keyIds, reason),
            workerPools: (poolId, keyId, pools) => env.POOLS.get(env.POOLS.idFromName(poolId)).workerPools(keyId, pools, pools.includes(poolId)),
            moveRuns: (poolId, fromKeyId, toKeyId) => env.POOLS.get(env.POOLS.idFromName(poolId)).moveRuns(fromKeyId, toKeyId),
        };
        this.directory = new Directory(new SqliteDirectoryStore(ctx.storage.sql), { now: () => this.clock.now() }, boards);
        this.signIns = new SignInProviders(env, (request) => this.fetcher(request), () => this.clock.now());
    }

    override async fetch(request: Request): Promise<Response> {
        try {
            const withoutKey = await this.routeWithoutKey(request);
            if (withoutKey !== null) return withoutKey;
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

    /** The calls made before there is a key: setting the server up, signing in, using a join link, and asking to be paired. Null for any other. */
    private async routeWithoutKey(request: Request): Promise<Response | null> {
        const method = request.method;
        const [collection, id, ...rest] = new URL(request.url).pathname.split("/").filter((segment) => segment !== "").map(decodeURIComponent);
        if (collection === "sign-in") return this.routeSignIn(request, id ?? null, rest);
        if (rest.length > 0) return null;
        if (collection === "setup" && id === undefined && method === "GET") return json(await this.directory.setupStatus());
        if (collection === "setup" && id === undefined && method === "POST") return json(await this.directory.setup(parseSetup(await readJson(request))), 201);
        if (collection === "join-links" && id === "use" && method === "POST") return json(await this.directory.useJoinLink(parseUseJoinLink(await readJson(request))), 201);
        if (collection !== "pairings") return null;
        if (id === undefined && method === "POST") return json(await this.directory.startPairing(parsePairingRequest(await readJson(request)), seenFrom(request)), 201);
        if (id !== undefined && method === "GET") return json(await this.directory.pairingStatus(id, bearer(request)));
        return null;
    }

    /** Signing in: with an email and a password, or with a provider (CONTEXT.md, decision 67). Every call under `/sign-in` is one made with no key. */
    private async routeSignIn(request: Request, provider: string | null, rest: string[]): Promise<Response> {
        const method = request.method;
        if (provider === null) {
            if (method === "GET") return json({ providers: this.signIns.offered() } satisfies SignInOptions);
            if (method === "POST") return json(await this.directory.signIn(parseSignIn(await readJson(request))));
            return notFound(request);
        }
        if (!(signInProviders as readonly string[]).includes(provider)) return errorResponse("notFound", `There is no provider ${provider} to sign in with: there are ${signInProviders.join(", ")}.`);
        const known = provider as SignInProvider;
        if (rest.length === 0 && method === "POST") {
            const verifier = parseSignInVerifier(await readJson(request));
            this.signIns.ensureOffered(known);
            const redirectUri = `${new URL(request.url).origin}/sign-in/${known}`;
            const { state, expiresAt } = await this.directory.beginSignIn(known, verifier, redirectUri);
            return json({ url: this.signIns.authorizeUrl(known, redirectUri, state), expiresAt: new Date(expiresAt).toISOString() } satisfies BeginSignInResponse);
        }
        if (rest.length === 1 && rest[0] === "key" && method === "POST") return json(await this.directory.signInKey(known, parseSignInVerifier(await readJson(request))));
        return notFound(request);
    }

    /**
     * The provider sent the browser back to `GET /sign-in/{provider}`, at `url`: the sign-in is ended with the emails it
     * vouches for, and the Cloudflare Worker sends the browser on to the dashboard with what this returns in its query,
     * for the dashboard to take the key with its verifier. A browser back twice with one state, as when Accept is clicked
     * twice, waits for the first, and goes on the same way.
     */
    async signInBack(provider: SignInProvider, url: string): Promise<Record<string, string>> {
        const back = new URL(url);
        const state = back.searchParams.get("state") ?? "";
        let ending = this.signInsBack.get(state);
        if (ending === undefined) {
            ending = this.endSignIn(provider, state, back).finally(() => this.signInsBack.delete(state));
            this.signInsBack.set(state, ending);
        }
        return (await ending) ? { signIn: provider } : { signInError: "The sign-in is unknown, or more than ten minutes old: sign in again." };
    }

    /** Ends the sign-in the state is for, unless it ended; false when the state is unknown, expired, or another provider's. */
    private async endSignIn(provider: SignInProvider, state: string, url: URL): Promise<boolean> {
        const signIn = await this.directory.signInFor(state);
        if (signIn === null || signIn.provider !== provider) return false;
        if (signIn.accountId !== null || signIn.error !== null) return true;
        const code = url.searchParams.get("code");
        const error = url.searchParams.get("error_description") ?? url.searchParams.get("error");
        if (code === null || error !== null) {
            await this.directory.endSignIn(signIn, { error: `${this.signIns.name(provider)} didn't sign you in: ${error ?? "it sent no code back."}` });
            return true;
        }
        try {
            await this.directory.endSignIn(signIn, { emails: await this.signIns.verifiedEmails(provider, code, signIn.redirectUri) });
        } catch (failure) {
            if (!(failure instanceof BoardError)) throw failure;
            await this.directory.endSignIn(signIn, { error: failure.message });
        }
        return true;
    }

    private async route(request: Request, principal: Principal): Promise<Response> {
        const method = request.method;
        const [collection, id, part, partId, ...rest] = new URL(request.url).pathname.split("/").filter((segment) => segment !== "").map(decodeURIComponent);
        if (rest.length > 0) return notFound(request);

        if (collection === "me" && id === undefined && method === "GET") return json(await this.directory.me(principal));

        if (collection === "accounts") {
            if (id === undefined && part === undefined) {
                if (method === "POST") return json(await this.directory.createAccount(principal, parseCreateAccount(await readJson(request))), 201);
                if (method === "GET") return json(await this.directory.listAccounts(principal));
            }
            if (id !== undefined && part === "role" && partId === undefined && method === "PUT") return json(await this.directory.setAccountRole(principal, id, parseSetAccountRole(await readJson(request))));
            if (id !== undefined && part === undefined && method === "PATCH") return json(await this.directory.updateAccount(principal, id, parseUpdateAccount(await readJson(request))));
            if (id !== undefined && part === undefined && method === "DELETE") return json(await this.directory.deleteAccount(principal, id));
            if (id !== undefined && part === "restore" && partId === undefined && method === "POST") return json(await this.directory.restoreAccount(principal, id));
            if (id !== undefined && part === "keys") {
                if (partId === undefined && method === "POST") return json(await this.directory.createKey(principal, id, parseCreateKey(await readJson(request))), 201);
                if (partId === undefined && method === "GET") return json(await this.directory.listKeys(principal, id));
                if (partId !== undefined && method === "DELETE") return json(await this.directory.revokeKey(principal, id, partId, new URL(request.url).searchParams.get("runsTo")));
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
            if (id !== undefined && part === "keys" && partId !== undefined && method === "PUT") return json(await this.directory.joinPool(principal, id, partId));
            if (id !== undefined && part === "keys" && partId !== undefined && method === "DELETE") return json(await this.directory.leavePool(principal, id, partId));
            if (id !== undefined && part === "join" && partId === undefined && method === "POST") return json(await this.directory.join(principal, id));
            if (id !== undefined && part === "join-links") {
                if (partId === undefined && method === "POST") return json(await this.directory.createJoinLink(principal, id), 201);
                if (partId === undefined && method === "GET") return json(await this.directory.listJoinLinks(principal, id));
                if (partId !== undefined && method === "DELETE") return json(await this.directory.revokeJoinLink(principal, id, partId));
            }
        }

        if (collection === "pairings" && part === undefined && method === "POST") {
            if (id === "find") return json(await this.directory.findPairing(principal, parseFindPairing(await readJson(request))));
            if (id === "approve") return json(await this.directory.approvePairing(principal, parseApprovePairing(await readJson(request))));
        }

        return notFound(request);
    }
}

/**
 * Where a machine asks from, as Cloudflare tells it: its address, which limits how many pairings wait from one place,
 * and that address with the city and country, for whoever approves it. Under `wrangler dev` there may be neither.
 */
function seenFrom(request: Request): { address: string | null; from: string | null } {
    const address = request.headers.get("CF-Connecting-IP");
    const cf = request.cf as { city?: unknown; country?: unknown } | undefined;
    const place = [cf?.city, cf?.country].filter((part): part is string => typeof part === "string" && part !== "").join(", ");
    const from = [address, place].filter((part) => part !== null && part !== "").join(" · ");
    return { address, from: from === "" ? null : from };
}

function notFound(request: Request): Response {
    return errorResponse("notFound", `There is no ${request.method} ${new URL(request.url).pathname}.`);
}
