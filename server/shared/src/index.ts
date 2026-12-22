// The wire types of tAIverns' API: what quest givers, peons, users and admins send to the server and get back.
// The server and @taiverns/client share them; the server's code is the reference for the protocol (CONTEXT.md, decision 20).
// Plain words throughout: a tAIvern is a Pool, a quest is a Job, a peon is a Worker, a user is an Account (CONTEXT.md, decisions 17, 22 and 33).
// Jobs, models, files and workers' connections are under their pool: /pools/{pool}/jobs, /pools/{pool}/models,
// /pools/{pool}/files, /pools/{pool}/workers/connect.

export * from "./connection-string";
export * from "./model-file-paths";

/** Any JSON value. A job's input and output are the kind's own JSON, which the server never reads. */
export type Json = null | boolean | number | string | Json[] | { [key: string]: Json };

/** A file's sha256, as 64 lowercase hex digits. Files never travel inside JSON: they are named by this everywhere. */
export type Sha256 = string;

/** An instant, as an ISO 8601 string in UTC, such as "2026-12-04T10:00:00.000Z". */
export type Instant = string;

/** The body of every error response: `{ "error": { "code": "notFound", "message": "…" } }`. */
export interface ErrorResponse {
    error: { code: ErrorCode; message: string };
}

export type ErrorCode =
    | "unauthorized" // 401: no key, or a key the server doesn't know or that was revoked
    | "forbidden" // 403: a key of the wrong role for this call, or a client key of another pool
    | "notFound" // 404: no such thing, or not the caller's (another account's job, a pool the caller isn't in, a file its pool doesn't hold)
    | "invalid" // 400: the request doesn't fit its type; the message names the field
    | "conflict" // 409: the job already ended in another way
    | "notLeased" // 409: the job (or this attempt of it) isn't leased to the calling worker any more; stop repeating the call
    | "missingFiles" // 400: files named in the request aren't in the pool's store
    | "hashMismatch" // 400: an upload's bytes don't have the sha256 it was named by
    | "tooLarge" // 413: a request or a file too big
    | "lengthRequired" // 411: an upload without a Content-Length
    | "storeUnreachable" // 400: a store being connected to a pool couldn't be written to and cleaned up, or a provider refused to sign its owner in; the message says what it answered
    | "storeNotOffered" // 400: the server offers no such store: no app of the server's is registered with that provider
    | "noStore" // 409: the call needs the pool's store, and its owner connected none: files then go directly between client and worker
    | "gone" // 410: a file the pool's store held, which the pool deleted once nothing named it any more; the message says when and why
    | "tooMany" // 429: too many pairings wait to be approved, from this address or in all; try again later
    | "workerAway"; // 503: the worker whose page was asked for is offline, or didn't answer; nothing is kept for it

// ---------------------------------------------------------------------------------------------------------------------
// Accounts, keys and pools. Every user has an account, with an email they sign in with and a role; every key belongs to
// an account and has a role of its own. A user's password is one of their account keys (CONTEXT.md, decision 45).

/**
 * What a key may do:
 * - client: post and follow jobs in its one pool (a quest giver);
 * - worker: run jobs in the pools its account belongs to (a peon), connecting to each pool it serves;
 * - account: act for its account (a user): open pools, add members to the pools it owns, join public ones, make its own client and worker keys, read the boards of its pools and cancel its own jobs. An admin's account key also does all an admin does. It is also the user's password.
 */
export type Role = "client" | "worker" | "account";

/**
 * What a user may do, whichever key they use (CONTEXT.md, decision 45):
 * - user: act for their own account;
 * - admin: also make users and set their roles, and do anything in any pool, for any account. Only through their own account key: their projects' client keys and their peons' worker keys stay those of a user.
 * The first admin is whoever sets the server up (`POST /setup`); the server keeps at least one admin who can sign in.
 */
export type AccountRole = "user" | "admin";

/**
 * A user's account. `POST /accounts` and `GET /accounts`, for admins; `PATCH /accounts/{id}`, by an admin or the
 * account's own account key, changes its name or email. `DELETE /accounts/{id}`, by an admin or the account's own
 * account key, deletes the user; `POST /accounts/{id}/restore`, by an admin, brings them back (CONTEXT.md, decision 44).
 */
export interface Account {
    id: string;
    name: string;
    /** What the user signs in with, in lower case, one user's alone; null for a user made before users had emails, who can't sign in until one is given. */
    email: string | null;
    role: AccountRole;
    createdAt: Instant;
    /** When the user was deleted; null while they aren't. A deleted user's keys don't work, and the pools they own are closed to all but admins, until an admin restores them. */
    deletedAt: Instant | null;
}

export interface CreateAccountRequest {
    name: string;
    email: string;
    /** Default user. */
    role?: AccountRole;
}

/** `PATCH /accounts/{id}`: what is left out stays. */
export interface UpdateAccountRequest {
    name?: string;
    email?: string;
}

/** `GET /setup`, with no key: whether the server waits for its first admin, as it does while no admin can sign in. */
export interface SetupStatus {
    open: boolean;
}

/** `POST /setup`, with no key, while the server waits for its first admin: whoever sends it first is that admin. */
export interface SetupRequest {
    name: string;
    email: string;
}

/** What `POST /setup` gives: the first admin, and their first account key, which is their password. */
export interface SetupResponse {
    account: Account;
    key: CreatedKey;
}

/** `POST /sign-in`, with no key: a user's email, and one of their account keys as the password. It answers with `Me` for that key. */
export interface SignInRequest {
    email: string;
    password: string;
}

/** The providers a user may also sign in with: an account there whose email is the user's (CONTEXT.md, decision 67). */
export const signInProviders = ["google", "microsoft", "github"] as const;
export type SignInProvider = (typeof signInProviders)[number];

/** Each provider's name, for what a person reads. */
export const signInProviderNames: Record<SignInProvider, string> = { google: "Google", microsoft: "Microsoft", github: "GitHub" };

/** The name of the account key a sign-in with a provider gives the browser. */
export function signInKeyName(provider: SignInProvider): string {
    return `Signed in with ${signInProviderNames[provider]}`;
}

/** `GET /sign-in`, with no key: the providers this server signs users in with, those its admin registered an app with. */
export interface SignInOptions {
    providers: SignInProvider[];
}

/**
 * `POST /sign-in/{provider}`, with no key: begins signing in there. `verifier` is a secret of the browser's own, which it
 * keeps and never puts in an address: only the browser that holds it gets the key the sign-in ends with.
 */
export interface BeginSignInRequest {
    verifier: string;
}

/** The fewest characters a sign-in's verifier has: a random secret, which no one guesses. */
export const verifierMinLength = 32;

/** Where to send the browser to sign in, for ten minutes; the provider sends it back to the server, which sends it on to the dashboard with `?signIn={provider}`. */
export interface BeginSignInResponse {
    url: string;
    expiresAt: Instant;
}

/** `POST /sign-in/{provider}/key`, with no key, once the browser is back: the sign-in's verifier, which it is ended with, once. */
export interface EndSignInRequest {
    verifier: string;
}

/** What `POST /sign-in/{provider}/key` gives: a new account key of the user's, the browser's to call with and to revoke as it signs out, and who it is. */
export interface SignedIn {
    key: CreatedKey;
    me: Me;
}

/** `PUT /accounts/{id}/role`, by an admin: makes a user an admin, or an admin a user again. */
export interface SetAccountRoleRequest {
    role: AccountRole;
}

/**
 * A key, without its secret. `GET /accounts/{id}/keys`; `DELETE /accounts/{id}/keys/{keyId}` revokes one, and with
 * `?runsTo={keyId}`, another worker key of the account, gives it what the revoked one's worker ran. A worker key's id is
 * also its worker's id.
 */
export interface Key {
    id: string;
    accountId: string;
    role: Role;
    name: string;
    /** The pool a client key posts to; null for other roles. */
    pool: string | null;
    /**
     * The open pools a worker key has joined, which its worker serves (CONTEXT.md, decision 60); null for other roles. In a
     * pool's list of keys (`GET /pools/{pool}/keys`), that pool alone, or none: the list says nothing of other pools.
     * `PUT /pools/{pool}/keys/{keyId}` joins one, by the key's own account key; `DELETE` leaves it, by that or the pool's owner.
     */
    pools: string[] | null;
    createdAt: Instant;
    revokedAt: Instant | null;
    /** The provider whose sign-in made this account key (CONTEXT.md, decision 67), which the dashboard revokes as it signs out; null for any other key. */
    signedInWith: SignInProvider | null;
}

/** `POST /accounts/{id}/keys`, by an admin, or by the account's own account key. A new account key is a new password, beside the old until it is revoked. */
export interface CreateKeyRequest {
    role: Role;
    name: string;
    /** Required for a client key: a pool the account belongs to. */
    pool?: string;
    /** For a worker key: the pools it joins, among those the account belongs to. None if not given: it is added to them later. */
    pools?: string[];
}

/** The secret is shown once and stored only hashed: send it as `Authorization: Bearer <secret>`. */
export interface CreatedKey extends Key {
    secret: string;
}

/** A tAIvern: a group of users who share their jobs and their workers. Private (members only, added by its owner) or public (anyone may join). */
export interface Pool {
    id: string;
    name: string;
    ownerAccountId: string;
    public: boolean;
    createdAt: Instant;
}

/** `POST /pools`, by an account key (its account owns the pool) or an admin (who may name another owner). The owner is the first member. */
export interface CreatePoolRequest {
    name: string;
    /** Default false. */
    public?: boolean;
    /** For admins only: the account that owns the pool, if not their own. */
    ownerAccountId?: string;
}

/** `GET /pools/{pool}/members`; `POST /pools/{pool}/members` ({ accountId }) adds one, by the owner or an admin; `DELETE /pools/{pool}/members/{accountId}` removes one; `POST /pools/{pool}/join` joins a public pool. */
export interface Member {
    accountId: string;
    /** The account's name, so that the pool's members know each other. */
    name: string;
    joinedAt: Instant;
    /** When the member was deleted as a user; null while they aren't. A deleted user stays a member, so that a restore brings them back. */
    deletedAt: Instant | null;
}

/**
 * `GET /me`, with any key: who the key is. The dashboard asks this first. Until users sign in (DESIGN.md, open
 * questions), the dashboard holds an account key; a signed-in session will answer the same way.
 */
export interface Me {
    role: Role;
    /** Whether the key does what an admin does: whether it is an admin's own account key. */
    admin: boolean;
    account: Account;
    /** The key, without its secret. */
    key: Key;
    /** The open pools the account belongs to, by id; for a worker key, those of them it has joined, which its worker serves. */
    pools: string[];
}

export interface AddMemberRequest {
    accountId: string;
}

// ---------------------------------------------------------------------------------------------------------------------
// How a worker's machine gets a key of its own, without a key being copied to it (CONTEXT.md, decision 38): a one-time
// join link, or pairing. Either way the worker gets a WorkerKey, and keeps it.

/** How long a join link works, unused. */
export const joinLinkSeconds = 60 * 60;

/** How long a pairing waits to be approved. */
export const pairingSeconds = 15 * 60;

/**
 * `POST /pools/{pool}/join-links`, by the pool's owner (account key) or an admin, makes one; `GET` lists those unused
 * and those used in the last day; `DELETE /pools/{pool}/join-links/{id}` revokes one. A link is the server's address
 * with `#/join/{code}` after it: a worker trades the code once for a worker key in the account of the link's maker.
 */
export interface JoinLink {
    id: string;
    pool: string;
    /** The account the worker's key goes into: the link's maker's, or the pool owner's when an admin made it. */
    accountId: string;
    createdAt: Instant;
    expiresAt: Instant;
    /** When a machine used it; null while unused. */
    usedAt: Instant | null;
    /** The name of the machine that used it. */
    machine: string | null;
    /** The worker key it got. */
    keyId: string | null;
}

/** The code is shown once: the server keeps only its hash. */
export interface CreatedJoinLink extends JoinLink {
    code: string;
}

/** `POST /join-links/use`, with no key: a machine trades a join link's code for a worker key of its own. */
export interface UseJoinLinkRequest {
    code: string;
    /** The machine's name, which names its key. */
    machine: string;
}

/** A worker's new key, shown this once, and the pools it is to serve. */
export interface WorkerKey {
    key: CreatedKey;
    pools: string[];
}

/** `POST /pairings`, with no key: a machine asks to be paired. */
export interface PairingRequest {
    machine: string;
}

/**
 * What the machine gets: the code a user enters in the dashboard, and a secret to ask with, as
 * `GET /pairings/{id}` with `Authorization: Bearer <secret>`, until the pairing is approved or expires.
 */
export interface NewPairing {
    id: string;
    code: string;
    secret: string;
    expiresAt: Instant;
}

/** `GET /pairings/{id}`: approved, the worker's key, given once; after that the pairing is gone. */
export type PairingStatus = { state: "waiting"; expiresAt: Instant } | ({ state: "approved" } & WorkerKey) | { state: "expired" };

/**
 * What a user sees of a pairing before approving it: `POST /pairings/find` ({ code }) with an account key. The code
 * goes in the body, never in an address, so that it reaches no log.
 */
export interface Pairing {
    machine: string;
    /** Where the machine asked from, as far as the server can tell: its address, and a place. */
    from: string | null;
    createdAt: Instant;
    expiresAt: Instant;
    /** The pools it was approved for; null while it waits. */
    pools: string[] | null;
    /** The worker key whose place it was approved to take; null while it waits, and for a new peon. */
    replaces: string | null;
}

export interface FindPairingRequest {
    code: string;
}

/**
 * `POST /pairings/approve`, with an account key: the worker's key goes into the key's account, to serve these pools, which
 * the account belongs to; or the machine takes the place of one of the account's peons, as when it is paired again.
 */
export interface ApprovePairingRequest {
    code: string;
    /** The pools a new peon serves. None when it replaces one, whose pools it keeps. */
    pools?: string[];
    /**
     * One of the account's worker keys, whose place the machine takes: the key keeps its id, name and pools, and the
     * machine gets a new secret for it, while the secret it had stops working. None for a new peon.
     */
    replaces?: string;
}

// ---------------------------------------------------------------------------------------------------------------------
// Jobs (quest givers), in a pool: /pools/{pool}/jobs.

/** queued ──offer──► leased ──first heartbeat──► running ──► succeeded | failed | cancelled; a lost or timed-out attempt goes back to queued. */
export type JobState = "queued" | "leased" | "running" | "succeeded" | "failed" | "cancelled";

/** Interactive jobs go before batch ones. Within a class, a higher value goes first. */
export type PriorityClass = "interactive" | "batch";

export interface Priority {
    class: PriorityClass;
    value: number;
}

/** What a worker's machine must have. Matched against the machine's totals, never its free memory. */
export interface Requirements {
    /** A GPU with one of these backends, such as ["cuda", "vulkan"]. */
    gpu?: string[];
    /** VRAM on one GPU (one with a listed backend, if `gpu` is given), in GB. */
    vramGb?: number;
    /** RAM on the machine, in GB. */
    ramGb?: number;
}

/** `POST /pools/{pool}/jobs`, with a client key of that pool. 201 with the new job, or 200 with the job already posted under the same idempotency key. */
export interface PostJobRequest {
    /** Such as "image.edit". A worker takes the job only if one of its plugins runs this kind. */
    kind: string;
    /**
     * The job's work, todo by todo, all of its kind and run with its model version: from 1 to `maxTodos`, with at most
     * `maxJobFiles` input files listed across them. A worker takes the whole job, runs every todo, and reports a result for
     * each (CONTEXT.md, decision 55). Default one todo with no input and no files.
     */
    todos?: Todo[];
    /**
     * A model of the pool, by name: the server resolves it to the version the name points at now, or to version N when
     * written "name@N", and records that version on the job. Default null: the job needs no model.
     */
    model?: string | null;
    /** Default {}. The model version's requirements apply too, beneath these: a field given here wins. */
    requirements?: Requirements;
    /** Default { class: "batch", value: 0 }. */
    priority?: Priority;
    /**
     * How long one todo may run. An attempt may run this long for each of the job's todos, from its offer: a job of 10
     * todos with a timeout of 60 seconds times out 600 seconds after its offer. A timed-out attempt is cancelled and
     * counts like a lost one. Default null: no limit.
     */
    timeoutSeconds?: number | null;
    /** How many attempts in all before the job fails. Default 3. */
    maxAttempts?: number;
    /** Posting again with the same key, from the same account, returns the job already posted. */
    idempotencyKey?: string | null;
    /**
     * Words to find the job by later, such as the project, the task or the session it was posted for, where one key posts
     * for several: `GET /pools/{pool}/jobs?tag=…` lists the jobs that carry every tag given. At most `maxTags`, each of 1
     * to `maxTagLength` characters and no control characters, matched as written; a tag given twice counts once. Default none.
     */
    tags?: string[];
    /**
     * How long the job waits for its client once the client has gone, while only that client has its input files: queued,
     * it is then cancelled (its `error` says why: `clientAway`) rather than wait for ever. The time runs from when the
     * last client serving the job went, or from the post if none came, and stops while one serves it again. Left out or
     * null, the pool's setting (`PoolSettings.clientAwaySeconds`), or else `clientAwayDefaultSeconds`. From
     * `clientAwayMinSeconds` to `clientAwayMaxSeconds`.
     */
    clientAwaySeconds?: number | null;
}

/** How long a job waits for its client once the client has gone, while only that client has its input files, unless the job or its pool says otherwise: an hour. */
export const clientAwayDefaultSeconds = 60 * 60;
/** The least a job may give its client to come back: a minute, for a dropped connection to be made again. */
export const clientAwayMinSeconds = 60;
/** The most a job may give its client to come back: a week. */
export const clientAwayMaxSeconds = 7 * 24 * 60 * 60;

/** The most todos a job may have. A quest giver with more work posts several jobs. */
export const maxTodos = 256;
/** The most input files a job may list, across its todos: a file listed by two todos counts twice. Input documents don't count. */
export const maxJobFiles = 1024;
/** The most tags a job may carry (`PostJobRequest.tags`), and a listing may ask for. */
export const maxTags = 16;
/** The longest a job's tag may be, in characters. */
export const maxTagLength = 100;
/** The most output files a job's result may list, across its todos. */
export const maxResultFiles = 4096;
/** The largest JSON document a todo may have as its input or output, in bytes. */
export const maxJsonBytes = 4 * 1024 * 1024;

/**
 * A JSON document that travels as a file (CONTEXT.md, decision 55): a todo's input, or its output. It goes between the
 * quest giver and the worker like any other file, directly or through the pool's store, and the server keeps only its
 * sha256 and size. Its bytes are JSON, in UTF-8.
 */
export interface JsonFile {
    sha256: Sha256;
    /** Its size in bytes, at most `maxJsonBytes`. */
    size: number;
}

/** One piece of a job's work: its own input and its own input files. */
export interface Todo {
    /** The kind's own input, as a JSON document; null for none. */
    input: JsonFile | null;
    /**
     * Input files, by sha256. A worker fetches each from the pool's store when the pool holds it, and otherwise directly
     * from the client, which serves the job while it is open (DESIGN.md, "Files").
     */
    files: Sha256[];
}

/** Progress, as a worker reports it in a heartbeat. */
export interface Progress {
    stage: string | null;
    step: number | null;
    steps: number | null;
    message: string | null;
    /** A preview, uploaded like any other file (CONTEXT.md, decision 13). */
    preview: Sha256 | null;
    /** The todo the worker is on, from 1, out of `todos`; null when it is on none, as while it loads the model. */
    todo: number | null;
    todos: number | null;
}

/** A job's result, the loot: one result for each of its todos, in their order. */
export interface JobResult {
    todos: TodoResult[];
}

/** How one todo ended. A todo that fails doesn't fail the others: the job succeeds when one of its todos does. */
export interface TodoResult {
    /** The todo's output document (`OutputDocument`): null when it failed, or succeeded with nothing to say. */
    output: JsonFile | null;
    /** Output files, by sha256: handed to the client directly, or uploaded to the pool's store, before the job is reported done. */
    files: Sha256[];
    /** Why it failed; null when it succeeded. */
    error: JobError | null;
}

/** What a todo's output document holds: the kind's own output, and what the plugin recorded of the todo's run, so that it can be replayed (DESIGN.md, principle 5). */
export interface OutputDocument {
    /** The kind's own output. */
    output: Json;
    seed: number | null;
    /** The settings the plugin actually used, defaults included. */
    parameters: Json;
}

export interface JobError {
    /**
     * A plugin's own code, or the server's: "lost", "lostTwice", "timedOut"; and "clientAway" for a job the server
     * cancelled because its client went with the only copy of its input files and didn't come back in time
     * (`PostJobRequest.clientAwaySeconds`). A client reads a code it doesn't know as it reads any: it is a string.
     */
    code: string | null;
    message: string;
    /** Whether another attempt may succeed. Plugin failures are final unless the plugin says otherwise. */
    retryable: boolean;
}

/** What a worker records of a run, so that it can be replayed and checked (DESIGN.md, principle 5). */
export interface RunRecord {
    /** The plugin's name. Plugins are built into the worker, so the worker's version says which plugin ran (CONTEXT.md, decision 21). */
    plugin: string;
    /** The plugin's own version, exactly: a replay knows what ran it. Null in records made before plugins had versions. */
    pluginVersion: string | null;
    workerVersion: string;
    /** The model used, as "name@version", with the sha256 of each of its files. Each todo's seed and settings are in its output document (`OutputDocument`). */
    model: { id: string; files: Sha256[] } | null;
    /** Milliseconds by phase, such as { "load": 61000, "run": 120000 }. */
    timings: Record<string, number>;
    /** How the attempt's files moved; null in records made before files moved directly. */
    transfer: TransferRecord | null;
}

/**
 * How files moved between a job's client and its worker (DESIGN.md, "Files"):
 * - local: directly, the two on one network;
 * - internet: directly, across the internet, each side's address found through STUN;
 * - store: through the pool's store, which held them already, or because no direct path could be made.
 */
export type TransferPath = "local" | "internet" | "store";

/** How an attempt's files moved: its input files, to the worker, and its output files, back. Null where none moved: there were none, or all were in the worker's cache. */
export interface TransferRecord {
    inputs: TransferPath | null;
    outputs: TransferPath | null;
}

/** succeeded, failed (by its plugin), lost (its lease expired, or its worker came back free), timedOut, or cancelled. */
export type AttemptOutcome = "succeeded" | "failed" | "lost" | "timedOut" | "cancelled";

/** One try at a job, by one worker. A job's record is its attempts: who ran it, how each ended, and what the worker recorded. */
export interface Attempt {
    number: number;
    worker: string;
    leasedAt: Instant;
    endedAt: Instant | null;
    outcome: AttemptOutcome | null;
    error: JobError | null;
    record: RunRecord | null;
}

/** `GET /pools/{pool}/jobs/{id}`: for a client key, its own account's jobs; for an account key, any job of a pool its account belongs to; for an admin, any. `POST /pools/{pool}/jobs/{id}/cancel`: the same, but an account key cancels only its own account's jobs. `DELETE /pools/{pool}/jobs/{id}`: an account key's own account's ended job, or any for the pool's owner, or an admin's: it is `gone` from then, with its input and loot. */
export interface Job {
    id: string;
    /** The pool it was posted to: the tAIvern. */
    pool: string;
    accountId: string;
    /** The key that posted it: the quest giver. */
    keyId: string;
    kind: string;
    /** Its work: each todo's input and files, by sha256. */
    todos: Todo[];
    /** The model's name. */
    model: string | null;
    /** The version of the model the job runs with, fixed when it was posted. */
    modelVersion: number | null;
    /** The job's own requirements over the model version's. */
    requirements: Requirements;
    priority: Priority;
    timeoutSeconds: number | null;
    maxAttempts: number;
    idempotencyKey: string | null;
    /** Words to find it by, as posted (`PostJobRequest.tags`). */
    tags: string[];
    /** How long it waits for its client once the client has gone, while only that client has its input files, as posted; null when it takes its pool's setting (`PostJobRequest.clientAwaySeconds`). */
    clientAwaySeconds: number | null;
    state: JobState;
    /** The worker holding it while it is leased or running. */
    worker: string | null;
    leaseExpiresAt: Instant | null;
    progress: Progress | null;
    result: JobResult | null;
    /** Why it failed; for a cancelled job, null when someone cancelled it, and the server's reason when the server did (`clientAway`). */
    error: JobError | null;
    /** Why a queued job waits, and its place in line; null for a job that isn't queued. */
    waiting: Waiting | null;
    attempts: Attempt[];
    createdAt: Instant;
    updatedAt: Instant;
    /**
     * When the peon on it took it, for its latest try, kept once it has ended: its processing time runs from here to
     * `endedAt`, and the time before it is the wait in line. Null while it is queued, also for another try, and for a job
     * that ended while queued.
     */
    startedAt: Instant | null;
    endedAt: Instant | null;
    /**
     * Until when the pool's store keeps the job's files, once it has ended: its inputs (input documents and files) and its
     * outputs (output documents and files, the loot), by the pool's times (`PoolSettings`). A file another job or a model
     * still names stays longer; once they have gone, the job can't be replayed from the store. Null while the job is open.
     */
    keptUntil: { inputs: Instant; outputs: Instant } | null;
}

// ---------------------------------------------------------------------------------------------------------------------
// The board at a glance, for the dashboard: what a pool's members (with their account keys) and admins read. Members
// see all of their pool's jobs, whoever posted them (DESIGN.md, principle 7); a client key still sees only its own
// account's. The board knows workers and jobs by id; `GET /pools/{pool}/members` and `GET /pools/{pool}/keys` name them.

/** A job without its todos, result and attempts: a row of the board. */
export interface JobSummary {
    id: string;
    accountId: string;
    /** The key that posted it: the quest giver. */
    keyId: string;
    kind: string;
    model: string | null;
    modelVersion: number | null;
    requirements: Requirements;
    priority: Priority;
    /** Words to find it by, as posted (`PostJobRequest.tags`). */
    tags: string[];
    /** How many todos it has. */
    todoCount: number;
    state: JobState;
    /** The worker holding it while it is leased or running. */
    worker: string | null;
    /** The worker of its latest attempt, which it keeps once that attempt has ended, as after the job has: who ran it. Null before any worker took it. */
    lastWorker: string | null;
    /** How many attempts have started: the attempt in progress is this one. */
    attemptCount: number;
    maxAttempts: number;
    progress: Progress | null;
    error: JobError | null;
    /** Why a queued job waits, and its place in line; null for a job that isn't queued. */
    waiting: Waiting | null;
    createdAt: Instant;
    updatedAt: Instant;
    /**
     * When the peon on it took it, for its latest try, kept once it has ended: its processing time runs from here to
     * `endedAt`, and the time before it is the wait in line. Null while it is queued, also for another try, and for a job
     * that ended while queued.
     */
    startedAt: Instant | null;
    endedAt: Instant | null;
}

/**
 * Why a queued job hasn't gone to a worker yet:
 * - noWorkers: no registered worker is connected to the pool;
 * - noPlugin: none of the connected workers has a plugin for the job's kind (the plugin its model version names, at that version or newer);
 * - requirements: some have the plugin, but none of their machines meets the job's requirements;
 * - busy: a connected worker could run it, and will once it is free and the jobs ahead of it are taken; or, for a worker
 *   that downloads no model by itself, once a person fetches the job's model on it (`downloadsModels`);
 * - clientAway: its input files are with its client, which doesn't serve it (`FollowMessage.serve`), and the pool's store
 *   doesn't hold them. Unless the client comes back by `Waiting.until`, the job is cancelled (`clientAway`).
 */
export type WaitingReason = "noWorkers" | "noPlugin" | "requirements" | "busy" | "clientAway";

export interface Waiting {
    reason: WaitingReason;
    /** 1 for the job next in line: interactive before batch, then the higher priority value, then the earlier posted. A worker with a later job's model loaded may take that one first. */
    position: number;
    /**
     * Given for `clientAway` alone: until when the job waits for its client, which is cancelled then unless its client came
     * back; null while the server hasn't yet seen since when the client is away.
     */
    until?: Instant | null;
}

/**
 * What a worker serving the pool is doing:
 * - offline: it has no open connection to the pool;
 * - connecting: it is connected and hasn't registered yet;
 * - idle: it waits for a job;
 * - working: it holds one of the pool's jobs;
 * - busy: it is connected but takes no job here for now: it runs one for another pool, or is between jobs.
 */
export type WorkerActivity = "offline" | "connecting" | "idle" | "working" | "busy";

/** How a worker's attempts at the pool's jobs ended. */
export interface WorkerStats {
    succeeded: number;
    failed: number;
    /** Lost (its lease expired) or timed out. */
    lost: number;
    /** The mean time of its succeeded attempts, from the offer to the report, in milliseconds; null before the first. */
    averageMs: number | null;
}

/** A worker that has connected to the pool, with what it last declared. Its id is its worker key's id. */
export interface WorkerStatus {
    id: string;
    accountId: string;
    activity: WorkerActivity;
    version: string | null;
    plugins: Plugin[] | null;
    machine: Machine | null;
    /** The pool's model version whose files it has loaded, if it is one of the pool's. */
    loadedModel: ModelRef | null;
    /** The pool's model versions whose files are all in its cache. */
    modelsOnDisk: ModelRef[];
    /** How many model files its cache holds, of this pool's models or any other's. */
    filesOnDisk: number;
    /** How full its cache of model files is. */
    cache: CacheUse | null;
    /** The pool's job it holds, while it is working. */
    job: JobSummary | null;
    /** Since when it has waited for a job, while it is idle. */
    readySince: Instant | null;
    lastSeenAt: Instant;
    /** Whether its own user can open its page over the server, to see and control it (`POST /pools/{pool}/workers/{worker}/page`): a worker built before its page could be needs an update. */
    servesPage: boolean;
    stats: WorkerStats;
}

/** `GET /pools/{pool}/board`: the pool's state at a glance. */
export interface BoardView {
    /** How many of the pool's jobs are in each state. */
    counts: Record<JobState, number>;
    /** How many jobs ended in the last 24 hours, by how. */
    lastDay: { succeeded: number; failed: number; cancelled: number };
    /** Every worker that has connected to the pool: working, idle, busy, connecting, then offline. */
    workers: WorkerStatus[];
    /** Leased and running jobs, in the order they were posted. */
    active: JobSummary[];
    /** The first queued jobs, in line order: at most `queuedShown`, of `counts.queued`. */
    queued: JobSummary[];
    /** The latest ended jobs, newest first: at most `recentShown`, a glance at what just ended; the history (`GET /pools/{pool}/jobs`) has the rest. */
    recent: JobSummary[];
}

/**
 * `GET /pools/{pool}/job-filters`, with an account key of the pool's or an admin's: the values its jobs were posted with,
 * each once and in order, to list its jobs by (`JobPage`). A value only deleted jobs had is no longer listed.
 */
export interface JobFilters {
    kinds: string[];
    /** The models' names, whatever their versions. */
    models: string[];
    tags: string[];
}

/**
 * `GET /pools/{pool}/jobs?state=…&kind=…&model=…&tag=…&worker=…&before=…&limit=…`: jobs of the pool, newest first. With a client key, its own
 * account's, as `GET /pools/{pool}/jobs/{id}` shows them, so that a quest giver that started again finds the jobs it left,
 * to follow or cancel them; with an account key of the pool's, all of them; with an admin's, all of them. `state` may be
 * given several times, such as `state=queued&state=leased&state=running` for those still open; `kind` for the jobs of
 * that kind, and `model` for those run with that model, by its name, whatever its version; `tag` several times, at most
 * `maxTags` times, for the jobs that carry every one of those tags; `worker`, a worker's key id, for the jobs it holds
 * now or, once they ended, ran the last attempt of; `before` is the `next` of the page before; `limit` is at most `jobPageLimit`, 50 when left out.
 */
export interface JobPage {
    jobs: JobSummary[];
    /** Pass as `before` for the next page; null on the last. */
    next: string | null;
}

/**
 * `GET /pools/{pool}/queue`, with a worker key or an account key of the pool's: what its queued jobs need, so that a peon
 * can say what it lacks to take them, and its person can turn on a plugin or fetch a model ahead (CONTEXT.md, decision 48).
 * A peon that has joined the pool takes its jobs, input and all; of those that wait, this gives what each needs and why it
 * waits, and nothing else: no input, no files, and not who posted it.
 */
export interface QueueView {
    /** How many jobs are queued: `jobs` holds the first of them, at most `queuedShown`. */
    count: number;
    /** The queued jobs, in line order. */
    jobs: QueuedJob[];
    /** The model versions those jobs run with, each once, as they were when the jobs were posted. */
    models: ModelVersion[];
}

/** A queued job, as a peon sees it: what it needs, and why it waits. */
export interface QueuedJob {
    id: string;
    kind: string;
    /** The model version it runs with, which `QueueView.models` holds with its plugin and files; null for a job with no model. */
    model: ModelRef | null;
    /** The job's own requirements over its model version's. */
    requirements: Requirements;
    priority: Priority;
    waiting: Waiting;
    createdAt: Instant;
}

export const queuedShown = 50;
export const recentShown = 5;
export const jobPageLimit = 100;

/**
 * `GET /pools/{pool}/stats?since=…`, with an account key of the pool's or an admin's: how the pool's attempts ended,
 * tallied as they end (CONTEXT.md, decision 78), for its Stats tab. `since`, a day as `YYYY-MM-DD` in UTC, leaves out
 * the days before it. The attempts of a deleted job stay counted, as work its worker did.
 */
export interface PoolStats {
    tallies: StatsTally[];
}

/** The attempts that ended on one day alike: at jobs of one kind, model version and quest giver, by one worker, ended the same way. */
export interface StatsTally {
    /** The day they ended, as `YYYY-MM-DD` in UTC. */
    day: string;
    kind: string;
    /** The model version their jobs ran with; null for jobs with no model. */
    model: ModelRef | null;
    /** The key that posted their jobs: the quest giver. */
    keyId: string;
    /** The worker that ran them: its key's id. */
    worker: string;
    outcome: AttemptOutcome;
    attempts: number;
    /** Their jobs' todos, together. */
    todos: number;
    /** Their time together, each from the offer to its end, in milliseconds. */
    ms: number;
}

// ---------------------------------------------------------------------------------------------------------------------
// Following jobs (CONTEXT.md, decision 18). A client (a quest giver) opens one WebSocket to its pool, `GET /pools/{pool}/events`,
// with its client key, and follows all the jobs it wants over it: it says which (`follow`), and each job it follows
// gets its state at once, then its state at each change, its progress, and its end, after which the job is no longer
// followed. When the socket drops, the client opens it again and follows the same jobs again: each answers with its
// state then, not with what was missed. The socket stays open until the client closes it, which it does once it
// follows nothing; the server closes it only when the key is revoked, or its account leaves the pool.
//
// Direct transfer (DESIGN.md, "Files"). The client that posted a job follows it with `serve` while the job is open: it
// holds the job's input files. Over the same socket go signals both ways between the client and the worker holding
// the job's lease, with which the two connect to each other and the files go between them. The server reads nothing of
// a signal: it passes it on, or answers the worker `clientAway` when no client serves the job. It also tells the worker
// `clientAway` when the last client serving its job stops, so that it stops waiting for an answer.

/** What the server sends of a job a client follows: its state now and at each change, its progress, then its end, after which the job is no longer followed. */
export type JobEvent =
    | { type: "state"; job: Job }
    | { type: "progress"; jobId: string; attempt: number; progress: Progress }
    | { type: "end"; job: Job };

/** A signal between a job's client and the worker holding its lease. What it says is theirs, at most 64 KB of JSON, and the server never reads it. */
export interface Signal {
    type: "signal";
    jobId: string;
    /** The attempt it belongs to: one for an attempt that isn't the job's current one is dropped. */
    attempt: number;
    signal: Json;
}

/**
 * Follows the jobs, at most `maxFollowedAtOnce` in a message: each answers with its state now (`state`), or its end if it
 * ended (`end`), or with an `error` naming it when the key may not see it. With `serve`, the client serves their files
 * too, and gets their workers' signals; without, it stops serving those it served. Following a job again changes only
 * whether it is served, and answers with its state again.
 */
export interface FollowMessage {
    type: "follow";
    jobs: string[];
    serve?: boolean;
}

/** Stops following the jobs, and serving those it served. */
export interface UnfollowMessage {
    type: "unfollow";
    jobs: string[];
}

/** What a client sends over `GET /pools/{pool}/events`: which jobs it follows, and signals for the workers of those it serves. */
export type ClientMessage = FollowMessage | UnfollowMessage | Signal;

/** The most jobs one `follow` or `unfollow` names: a client that follows more sends several. */
export const maxFollowedAtOnce = 500;

/** A refusal over the socket: of a job it can't follow, which it names (no such job, another account's, or one deleted: `gone`), or of a message that doesn't fit, with no job. */
export interface ClientError {
    type: "error";
    jobId: string | null;
    code: ErrorCode;
    message: string;
}

/** What a client gets over `GET /pools/{pool}/events`: the events of the jobs it follows, the signals of the workers of those it serves, and refusals. */
export type ClientEvent = JobEvent | Signal | ClientError;

// ---------------------------------------------------------------------------------------------------------------------
// Workers (peons). A worker opens `GET /pools/{pool}/workers/connect`, a WebSocket, with its worker key, to each pool it
// serves (pools its account belongs to), and keeps them open. Over each it registers, says when it is free or busy, is
// offered a job with a lease, and renews the lease with heartbeats. Each connection starts unregistered: register first,
// also after a reconnect mid-job.
// A worker runs one job at a time across all its pools: once it takes a job from one pool, it says `busy` to the others,
// and declines an offer that crossed its `busy`. Once the job's outcome is accepted, it says `ready` to all of them.
// A job's outcome goes over HTTP (`POST /pools/{pool}/jobs/{id}/done` or `/failed`), repeated until accepted.

/** A plugin the worker has turned on. Plugins are built into the worker, and each has a version, such as "1.2.0". */
export interface Plugin {
    name: string;
    version: string;
    kinds: string[];
    /** The files a model of the plugin is made of, each by its role; absent when the worker doesn't say (one built before plugins said). */
    roles?: PluginRole[];
}

/**
 * A file a model of a plugin is made of: its role, a few plain words on what it is, for people adding a model, whether
 * the plugin needs it, and patterns of file names that recognise it. A pattern holds `*` for any run of characters and `?`
 * for one, case ignored; one without a `/` is matched against the file's name, one with a `/` against its path. A file is
 * guessed to play the first role, in the plugin's order, with a pattern that matches it, so narrow patterns ("*vae*") come
 * before wide ones ("*.safetensors"). The server only checks their shape and passes them on: it knows nothing about AI.
 */
export interface PluginRole {
    role: string;
    about: string;
    required: boolean;
    patterns: string[];
}

/** How full a worker's cache of model files is, in bytes. */
export interface CacheUse {
    usedBytes: number;
    budgetBytes: number;
}

export interface Gpu {
    name: string;
    /** Such as ["cuda", "vulkan"]. */
    backends: string[];
    vramTotalGb: number;
    /** Null where the driver doesn't say. */
    vramFreeGb: number | null;
}

export interface Machine {
    gpus: Gpu[];
    ramTotalGb: number;
    ramFreeGb: number;
}

/** Free memory now: RAM, and VRAM on each GPU in the order of `Machine.gpus`, null where the driver doesn't say. */
export interface FreeMemory {
    ramGb: number;
    vramGb: (number | null)[];
}

/**
 * Sent first, and again whenever the plugins or the cache change. Answered with `registered`, and never with an offer:
 * the worker then says `ready` (or `busy`, or a heartbeat with its job), and offers follow that. A worker keeps no
 * catalog: it knows models only by their files, and the pool says which of its models those make.
 */
export interface RegisterMessage {
    type: "register";
    /** The version of this protocol the worker speaks: `workerProtocol`. One that speaks another, or leaves it out as workers did before todos, is refused. */
    protocol?: number;
    workerVersion: string;
    plugins: Plugin[];
    machine: Machine;
    /** The files of the model loaded; empty when none is. */
    loadedFiles: Sha256[];
    /** The model files in the worker's cache. */
    filesOnDisk: Sha256[];
    cache: CacheUse | null;
    /**
     * Whether the worker downloads the files of a job's model that it lacks; true when left out. A worker that doesn't is
     * offered only jobs whose model files are all on its disk: a person fetches a model ahead first (DESIGN.md, "The innkeeper").
     */
    downloadsModels?: boolean;
    /** Whether it answers what its own user asks of its page (`pageRequest`); false when left out, as by workers built before it. */
    servesPage?: boolean;
}

/**
 * The worker holds no job and wants one. Answered with an `offer`, or with `waiting` (an offer then comes when a job does).
 * Any job still leased to the worker is taken as lost, so report a job's outcome before saying ready.
 */
export interface ReadyMessage {
    type: "ready";
}

/** Every few seconds, idle or not. With a job, it renews the lease and carries progress. Answered with `heartbeatAck`, after a `cancel` if the job isn't the worker's any more. */
export interface HeartbeatMessage {
    type: "heartbeat";
    job: { id: string; attempt: number; progress: Progress | null } | null;
    /** The files of the model loaded; empty when none is. */
    loadedFiles: Sha256[];
    freeMemory: FreeMemory;
}

/** The worker took a job from another pool: no offers until it says ready. Answered with `busyAck`. */
export interface BusyMessage {
    type: "busy";
}

/** The worker turns down an offer, because it took a job from another pool meanwhile. The job goes back on the board at once, with no attempt counted. Answered with `declineAck`. */
export interface DeclineMessage {
    type: "decline";
    jobId: string;
    attempt: number;
}

export type WorkerMessage = RegisterMessage | ReadyMessage | HeartbeatMessage | BusyMessage | DeclineMessage | Signal;

/** The version of the worker's protocol the server speaks: 2 since jobs have todos. */
export const workerProtocol = 2;

/** The model version a job runs with, as a worker gets it: the plugin it needs, and the files to fetch by hash. */
export interface OfferedModel {
    name: string;
    version: number;
    plugin: string;
    /** The plugin's version, at least: null for any. */
    pluginVersion: string | null;
    files: ModelFile[];
    defaults: Json;
}

/** A job leased to a worker: everything it needs to run it. */
export interface JobOffer {
    id: string;
    kind: string;
    /** The todos to run, each with its input document and files to fetch by hash. The result has one for each, in this order. */
    todos: Todo[];
    model: OfferedModel | null;
    requirements: Requirements;
    attempt: number;
    leaseExpiresAt: Instant;
    /** When the attempt times out, if the job has a timeout: its timeout for each todo, from the offer. */
    deadlineAt: Instant | null;
}

/**
 * Why a worker must stop a job: the quest giver cancelled it, it timed out, its lease is no longer the worker's, or the
 * worker left the pool (its key was removed from it, or revoked), and the job went back on the board.
 */
export type CancelReason = "cancelled" | "timedOut" | "lost" | "left";

export type ServerMessage =
    | { type: "registered"; workerId: string; leaseSeconds: number }
    | { type: "offer"; job: JobOffer }
    | { type: "waiting" }
    | { type: "heartbeatAck"; lease: { jobId: string; attempt: number; expiresAt: Instant } | null }
    | { type: "busyAck" }
    | { type: "declineAck" }
    | { type: "cancel"; jobId: string; attempt: number; reason: CancelReason }
    /** The pools the worker's key has joined, which it serves, whenever they change: it connects to those it doesn't, and leaves the others. */
    | { type: "pools"; pools: string[] }
    /** A signal from the job's client, for the attempt the worker holds. */
    | Signal
    /** No client serves the job: a signal the worker sent for it went nowhere. */
    | { type: "clientAway"; jobId: string; attempt: number }
    /** What the worker's own user asks of its page, sent whatever the worker does, a job in hand too. It answers with `POST /pools/{pool}/workers/{worker}/page/{id}`, a `PageAnswer`. */
    | ({ type: "pageRequest"; id: string } & Required<PageRequest>)
    | { type: "error"; code: ErrorCode; message: string };

/**
 * What a worker's page, open on the dashboard, asks of its worker: `POST /pools/{pool}/workers/{worker}/page`, with the
 * account key of the worker's own user (CONTEXT.md, decision 84). The page is the worker's own, and so is what it may ask:
 * the server passes both on without knowing them. 200 with a `PageAnswer`, whatever status that says; 503 workerAway when
 * the worker is offline or doesn't answer; 409 conflict when it is too old to.
 */
export interface PageRequest {
    method: PageMethod;
    /** A path relative to the page, with its query; empty for the page itself. */
    path: string;
    body?: Json;
}

export const pageMethods = ["GET", "POST", "DELETE"] as const;
export type PageMethod = (typeof pageMethods)[number];

/** A worker's answer to a `PageRequest`, as HTTP has it. */
export interface PageAnswer {
    status: number;
    contentType: string | null;
    /** The bytes, in base64: a page holds pictures too. */
    body: string;
}

/**
 * The codes the server closes a connection with, besides a plain close. `replaced`: a worker's, when another connection
 * opened to the pool with its key and takes its place; a key runs one peon, so the peon closed ends rather than connect
 * again (CONTEXT.md, decision 65). `removed`: a worker's or a client's, when its key may no longer reach the pool: it was
 * revoked, it left the pool, or its user, or the pool's owner, was deleted.
 */
export const closeCodes = { replaced: 4000, removed: 4001 } as const;

/**
 * `POST /pools/{pool}/jobs/{id}/done`, with the worker key: the attempt ran every todo. 200 with the job, also on a
 * repeat; 409 notLeased when the attempt isn't the worker's any more. The job succeeds when one of its todos did; when
 * every todo failed, it fails, with the first todo's error.
 */
export interface DoneRequest {
    attempt: number;
    /** One result for each of the job's todos, in their order. */
    result: JobResult;
    record: RunRecord;
}

/** `POST /pools/{pool}/jobs/{id}/failed`, with the worker key. 200 with the job, also on a repeat; 409 notLeased when the attempt isn't the worker's any more. */
export interface FailedRequest {
    attempt: number;
    error: { message: string; code?: string | null; retryable?: boolean };
    record?: RunRecord | null;
}

// ---------------------------------------------------------------------------------------------------------------------
// Models, each tAIvern's own (CONTEXT.md, decision 27): /pools/{pool}/models. A model's name is only a label, like a
// Docker tag. A model has versions, each a set of files by sha256, and the name points at one of them; adding a version
// moves the pointer. Versions are never removed, so that old jobs can be replayed, and the files they name are kept.

/**
 * One file of a model version. `url` says where to download it, such as a model hub; null when it is in the pool's file
 * store. `path` is its name in the version's folder, which the peon lays the version's files out in (CONTEXT.md, decision 54).
 */
export interface ModelFile {
    /** What the file is to the plugin, such as "diffusion", "vae" or "text-encoder". */
    role: string;
    sha256: Sha256;
    /** In bytes. */
    size: number;
    url: string | null;
    /**
     * Its path in the version's folder, relative, with "/" between folders: "onnx/model.onnx", "tokenizer.json". A version
     * names all its files or none: one added without names, as before files had them, has none, and the peon hands its
     * files over where they are, by hash, with no folder. Checked as `modelFilePathsProblems` says.
     */
    path: string | null;
}

/** A model's name: letters, digits, dots, dashes and underscores, starting with a letter or a digit. It goes in paths, and "name@3" names a version. */
export const modelNamePattern = /^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$/;

/** A model's name and one of its versions. */
export interface ModelRef {
    name: string;
    version: number;
}

/** A version of a model: what runs it, and its files. */
export interface ModelVersion {
    name: string;
    /** 1, 2, 3…: the order versions were added in. */
    version: number;
    /** The plugin that runs it, by name. */
    plugin: string;
    /** The plugin's version, at least; null for any. */
    pluginVersion: string | null;
    /** The kinds of job it is for, such as ["image.generate", "image.edit"]. */
    kinds: string[];
    files: ModelFile[];
    requirements: Requirements;
    licence: string | null;
    /** Defaults for the plugin's settings, which the worker gets with each job. */
    defaults: Json;
    /** Where it came from, such as "huggingface:my-org/my-image-model@<commit>". */
    source: string | null;
    /** Who added it. */
    accountId: string | null;
    keyId: string | null;
    createdAt: Instant;
}

/** `GET /pools/{pool}/models`: each of the pool's models, with the version its name points at. */
export interface Model {
    name: string;
    current: ModelVersion;
    /** How many versions it has. */
    versions: number;
    createdAt: Instant;
    updatedAt: Instant;
}

/**
 * `POST /pools/{pool}/models/{name}/versions`, with a key of the pool's owner (its account key, or a client key of the owner's), or an admin's: adds a version and
 * points the name at it, 201 with the version. A version like the current one in all but who added it changes nothing:
 * 200 with the current one. A file with no url must be in the pool's file store already.
 * `GET /pools/{pool}/models/{name}/versions` lists them, newest first; `GET …/versions/{n}` is one.
 * `PUT /pools/{pool}/models/{name}/current` ({ version }) points the name at another version, with the same keys.
 * Any key of the pool reads its models; a worker key adds none: a worker reports what it has and runs what it is given.
 */
export interface AddModelVersionRequest {
    plugin: string;
    pluginVersion?: string | null;
    kinds: string[];
    /** Each file, with its path in the version's folder (`ModelFile.path`): give every file one, or none. */
    files: { role: string; sha256: Sha256; size: number; url?: string | null; path?: string | null }[];
    requirements?: Requirements;
    licence?: string | null;
    defaults?: Json;
    source?: string | null;
}

export interface SetCurrentVersionRequest {
    version: number;
}

// ---------------------------------------------------------------------------------------------------------------------
// Files, by sha256, held per pool (DESIGN.md, "Files"), in the store its owner connected (PoolStore); a pool with none
// holds no files, and they go directly between client and worker. A pool holds a file only once it was uploaded to it, and only that
// pool's keys can learn that it holds it or read it: `HEAD /pools/{pool}/files/{sha256}` and
// `GET /pools/{pool}/files/{sha256}`. The GET takes a Range, to resume a download; with `?redirect=1` it may answer with
// a redirect to a link to the store instead of the bytes: a presigned link to a bucket, or one OneDrive or Google Drive
// reads with no other key.

/** `POST /pools/{pool}/files`, with any key of the pool: ask to upload a file. */
export interface UploadRequest {
    sha256: Sha256;
    /** In bytes. */
    size: number;
}

/** One request of an upload: send exactly this (method, url, headers), with no key, and the bytes from `offset`, `length` of them. */
export interface UploadPart {
    method: "PUT";
    url: string;
    headers: Record<string, string>;
    offset: number;
    length: number;
}

/**
 * How to upload a file: send each part, one after another, in order; then, if `complete` is given, send it
 * (`CompleteUploadRequest`). A small file is one part; a big one comes in many. The links may point at a bucket
 * (presigned), at OneDrive or Google Drive, or at the server; the client does the same either way.
 */
export interface UploadPlan {
    parts: UploadPart[];
    complete: { method: "POST"; url: string; headers: Record<string, string> } | null;
    /**
     * Whether the complete names each part by the ETag header its response carried, which a bucket puts the parts
     * together by. False for a store that needs none: a part whose response carries none is then named by "". A server
     * from before it was added leaves it out, which is true.
     */
    etags?: boolean;
    expiresAt: Instant;
}

export interface CompleteUploadRequest {
    /** Each part's number (1 for the first) and the ETag its response carried ("" for none, when the plan needs none). */
    parts: { partNumber: number; etag: string }[];
}

/** `exists` true: the pool already holds the file, and `upload` is null. A file another pool holds is uploaded again: the upload proves the bytes. */
export interface UploadResponse {
    sha256: Sha256;
    exists: boolean;
    upload: UploadPlan | null;
}

// ---------------------------------------------------------------------------------------------------------------------
// A pool's settings, which its owner changes. `GET /pools/{pool}/settings`, with a member's account key or an admin's;
// `PATCH /pools/{pool}/settings`, with the owner's account key or an admin's.

/** `GET /pools/{pool}/settings`. A null is the server's default. */
export interface PoolSettings {
    /** How long a job waits for its client once the client has gone, while only that client has its input files, unless the job says (`PostJobRequest.clientAwaySeconds`); null for `clientAwayDefaultSeconds`. */
    clientAwaySeconds: number | null;
    /** How long the pool's store keeps a job's input documents and files after the job ends, unless something else names them; null for `keepInputsDefaultSeconds`. */
    keepInputsSeconds: number | null;
    /** How long the pool's store keeps a job's output documents and files, its loot, after the job ends, unless something else names them; null for `keepOutputsDefaultSeconds`. */
    keepOutputsSeconds: number | null;
    /** How long the pool's store keeps a removed model version's files, unless something else names them; null for `keepModelFilesDefaultSeconds`. */
    keepModelFilesSeconds: number | null;
}

/** `PATCH /pools/{pool}/settings`: what is left out stays, and a null goes back to the server's default. Answered with the settings as they are then. */
export interface UpdatePoolSettingsRequest {
    clientAwaySeconds?: number | null;
    /** From 0, deleted as the job ends, to `keepMaxSeconds`. */
    keepInputsSeconds?: number | null;
    /** From `keepOutputsMinSeconds`, so that a client can still collect them, to `keepMaxSeconds`. */
    keepOutputsSeconds?: number | null;
    /** From 0 to `keepMaxSeconds`. */
    keepModelFilesSeconds?: number | null;
}

// How long a pool's store keeps files that nothing names any more (CONTEXT.md, decision 61; DESIGN.md, "Files"): the
// server's defaults, which a pool's owner may change for the pool (`PoolSettings`).

/** A job's input documents and files, after it ends: 30 days. */
export const keepInputsDefaultSeconds = 30 * 24 * 60 * 60;
/** A job's output documents and files, after it ends: 30 days. */
export const keepOutputsDefaultSeconds = 30 * 24 * 60 * 60;
/** A removed model version's files: 7 days. */
export const keepModelFilesDefaultSeconds = 7 * 24 * 60 * 60;
/** The least a pool may keep a job's outputs: an hour, for its client to collect them. */
export const keepOutputsMinSeconds = 60 * 60;
/** The most a pool may keep anything by its times: ten years. */
export const keepMaxSeconds = 10 * 365 * 24 * 60 * 60;
/** A file nothing named yet, after it came: a day, for a client to post the job it uploaded it for, a worker to report done, or a model version to be added. Not a setting. */
export const keepUnusedSeconds = 24 * 60 * 60;

/** The times that apply to a pool: its owner's, or else the server's. */
export interface KeepTimes {
    inputsSeconds: number;
    outputsSeconds: number;
    modelFilesSeconds: number;
    /** `keepUnusedSeconds`. */
    unusedSeconds: number;
}

/**
 * What last kept a file, and so why it goes: a job's inputs or outputs, a deleted job, a removed model version, or
 * nothing but its having come lately (an upload no job or model named).
 */
export type KeptFor = "input" | "output" | "deleted" | "model" | "unused";

/** A file the pool's store will delete, or deleted. */
export interface KeptFile {
    sha256: Sha256;
    size: number;
    keptFor: KeptFor;
    /** When it goes, for a file due; when it went, for one deleted. */
    at: Instant;
}

export interface FileCount {
    files: number;
    bytes: number;
}

/** Why the pool deletes nothing for now. */
export interface StorageProblem {
    /** "sharedBucket": another pool marked the bucket as its own too; "storeUnreachable": the store refused, and the message says what it answered. */
    code: "sharedBucket" | "storeUnreachable";
    message: string;
    at: Instant;
}

/** `GET /pools/{pool}/storage`, the owner's: what the pool's store holds, what the pool will delete from it and what it deleted. */
export interface PoolStorage {
    times: KeepTimes;
    /** The files the pool holds, by its own count. */
    held: FileCount;
    /** What goes within a day, and within a week (that day's included), as things stand. */
    due: { day: FileCount; week: FileCount };
    /** The next files due, soonest first: at most `storageShown`. */
    next: KeptFile[];
    /** Every file the pool deleted. */
    deleted: FileCount;
    /** The last files deleted, newest first: at most `storageShown`, of the last year. */
    recent: KeptFile[];
    /** When the pool may start deleting from its store: a day after it marked the bucket as its own. Null while it hasn't, as before it first wakes with a store. */
    deletesFrom: Instant | null;
    problem: StorageProblem | null;
}

/** How many files `PoolStorage` lists of those due and those deleted. */
export const storageShown = 20;

// ---------------------------------------------------------------------------------------------------------------------
// A pool's file store (CONTEXT.md, decisions 36 and 62): an S3-compatible bucket its owner connects with a key, such as
// one of Cloudflare R2's, whose endpoint is https://{account id}.r2.cloudflarestorage.com; or a folder of the pool's own
// in its owner's OneDrive or Google Drive, connected by signing in there. The server keeps the key, or the account's
// tokens, and hands out links that need neither, so that the bytes go straight between the store and the client.
// `GET` and `DELETE /pools/{pool}/store`, `PUT /pools/{pool}/store` for a bucket and
// `POST /pools/{pool}/store/authorize` for an account, with the owner's account key or an admin's.

/** Where a pool's files go: an S3-compatible bucket, or a folder in its owner's OneDrive or Google Drive. */
export type StoreKind = "s3" | "onedrive" | "googleDrive";

/** A store its owner signs in to, rather than pasting a key. */
export type AccountStoreKind = Exclude<StoreKind, "s3">;

/** `GET /pools/{pool}/store`: the store connected, without its secret or the account's tokens, which no call ever returns. 404 when none is. */
export type PoolStore = BucketStore | AccountStore;

export interface BucketStore {
    kind: "s3";
    /** The endpoint's origin: https://host[:port], or http:// for a store on a local network. */
    endpoint: string;
    bucket: string;
    accessKeyId: string;
    region: string;
    connectedAt: Instant;
}

export interface AccountStore {
    kind: AccountStoreKind;
    /** The account signed in to, as its provider names it, such as its email; null when the provider named none. */
    account: string | null;
    /** The folder the pool's files go to, as its owner finds it there: one of the pool's own. */
    folder: string;
    connectedAt: Instant;
}

/**
 * `POST /pools/{pool}/store/authorize`: where to send the owner's browser to sign in to the account, for the next ten
 * minutes. The provider sends the browser back to the server's `/oauth/{kind}`, which connects a folder of the pool's
 * own in the account, in place of any store connected before, once it put one file in it and deleted it again. It then
 * goes on to the dashboard's Storage tab, with `?store=connected`, or `?storeError=` and why, before the `#`.
 * `storeNotOffered` when the server has no app registered with that provider.
 */
export interface AuthorizeStoreRequest {
    kind: AccountStoreKind;
}

export interface AuthorizeStoreResponse {
    url: string;
    expiresAt: Instant;
}

/** `PUT /pools/{pool}/store`: connects a bucket, in place of any store connected before. The server first puts one object in it and deletes it again; if either fails, nothing is saved (`storeUnreachable`). */
export interface ConnectStoreRequest {
    endpoint: string;
    bucket: string;
    accessKeyId: string;
    secretAccessKey: string;
    /** Default "auto", which R2 takes. */
    region?: string;
}
