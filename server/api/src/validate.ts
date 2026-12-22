// Checks that what callers send fits the wire types, and fills in the defaults. A refusal names the field.

import type { AccountRole, AccountStoreKind, AddMemberRequest, ApprovePairingRequest, AuthorizeStoreRequest, CacheUse, ClientMessage, CompleteUploadRequest, CreateAccountRequest, CreateKeyRequest, CreatePoolRequest, DoneRequest, FindPairingRequest, FreeMemory, Gpu, Json, JobError, JobState, JsonFile, Machine, ModelFile, PageAnswer, PageRequest, PairingRequest, Plugin, PluginRole, Priority, Progress, Requirements, Role, RunRecord, SetAccountRoleRequest, SetupRequest, Sha256, Signal, SignInRequest, Todo, TodoResult, TransferPath, TransferRecord, UpdateAccountRequest, UpdatePoolSettingsRequest, UploadRequest, UseJoinLinkRequest, WorkerMessage } from "@taiverns/shared";
import { clientAwayMaxSeconds, clientAwayMinSeconds, jobPageLimit, keepMaxSeconds, keepOutputsMinSeconds, maxFollowedAtOnce, maxJobFiles, maxJsonBytes, maxModelFilePathLength, maxResultFiles, maxTagLength, maxTags, maxTodos, modelFilePathsProblems, pageMethods, verifierMinLength } from "@taiverns/shared";
import { dayNumber } from "./days";
import { BoardError } from "./errors";
import type { S3Credentials } from "./presign";

/** A job as posted, with every default filled in. */
export interface NewJob {
    kind: string;
    todos: Todo[];
    model: string | null;
    requirements: Requirements;
    priority: Priority;
    timeoutSeconds: number | null;
    maxAttempts: number;
    idempotencyKey: string | null;
    tags: string[];
    clientAwaySeconds: number | null;
}

/** A failure as reported, with its defaults filled in. */
export interface Failure {
    attempt: number;
    error: JobError;
    record: RunRecord | null;
}

/** A model version as added, with every default filled in. */
export interface NewModelVersion {
    plugin: string;
    pluginVersion: string | null;
    kinds: string[];
    files: ModelFile[];
    requirements: Requirements;
    licence: string | null;
    defaults: Json;
    source: string | null;
}

export const defaultMaxAttempts = 3;
const maxAttemptsLimit = 20;
const sha256Pattern = /^[0-9a-f]{64}$/;

export function isSha256(value: string): boolean {
    return sha256Pattern.test(value);
}

export function parsePostJob(body: unknown): NewJob {
    const fields = object(body, "the job");
    // A client from before todos sends these: its jobs would lose their input, so it is told to update.
    if (fields.input !== undefined || fields.files !== undefined) throw new BoardError("invalid", "A job's input and files go in its todos, as { todos: [{ input, files }] }, with each input a JSON document by sha256: update the client.");
    return {
        kind: string(fields.kind, "kind"),
        todos: optional(fields.todos, "todos", [{ input: null, files: [] }], todos),
        model: nullable(fields.model, "model", (value, path) => string(value, path)),
        requirements: optional(fields.requirements, "requirements", {}, requirements),
        priority: optional(fields.priority, "priority", { class: "batch", value: 0 }, priority),
        timeoutSeconds: nullable(fields.timeoutSeconds, "timeoutSeconds", (value, path) => number(value, path, { integer: true, min: 1 })),
        maxAttempts: optional(fields.maxAttempts, "maxAttempts", defaultMaxAttempts, (value, path) => number(value, path, { integer: true, min: 1, max: maxAttemptsLimit })),
        idempotencyKey: nullable(fields.idempotencyKey, "idempotencyKey", (value, path) => string(value, path)),
        tags: optional(fields.tags, "tags", [], (value, path) => [...new Set(array(value, path, tag, maxTags))]),
        clientAwaySeconds: nullable(fields.clientAwaySeconds, "clientAwaySeconds", clientAwaySeconds),
    };
}

/** A job's tag, to find it by: 1 to `maxTagLength` characters, none of them a control character. */
function tag(value: unknown, path: string): string {
    const text = string(value, path, maxTagLength);
    if (/\p{Cc}/u.test(text)) throw new BoardError("invalid", `${path} may hold no control characters, such as a line break.`);
    return text;
}

/** A job's todos: from 1 to `maxTodos`, listing at most `maxJobFiles` input files in all. */
function todos(value: unknown, path: string): Todo[] {
    if (!Array.isArray(value)) throw new BoardError("invalid", `${path} must be an array.`);
    if (value.length === 0) throw new BoardError("invalid", `${path} must hold at least one todo.`);
    if (value.length > maxTodos) throw new BoardError("invalid", `A job may have at most ${maxTodos} todos, and this one has ${value.length}: post the rest as other jobs.`);
    const parsed = value.map((item, index) => todo(item, `${path}[${index}]`));
    const listed = parsed.reduce((sum, item) => sum + item.files.length, 0);
    if (listed > maxJobFiles) throw new BoardError("invalid", `A job may list at most ${maxJobFiles} input files across its todos, and this one lists ${listed}: post some of its todos as other jobs.`);
    return parsed;
}

function todo(value: unknown, path: string): Todo {
    const fields = object(value, path);
    return { input: nullable(fields.input, `${path}.input`, jsonFile), files: optional(fields.files, `${path}.files`, [], (item, itemPath) => array(item, itemPath, sha256, maxJobFiles)) };
}

function jsonFile(value: unknown, path: string): JsonFile {
    const fields = object(value, path);
    const sha = sha256(fields.sha256, `${path}.sha256`);
    const size = number(fields.size, `${path}.size`, { integer: true, min: 1 });
    if (size > maxJsonBytes) throw new BoardError("invalid", `${path} is ${size} bytes, and a todo's JSON document may be at most ${maxJsonBytes}: put what is big in a file of its own.`);
    return { sha256: sha, size };
}

export function parseDone(body: unknown): DoneRequest {
    const fields = object(body, "the report");
    const result = object(fields.result, "result");
    const results = array(result.todos, "result.todos", todoResult, maxTodos);
    const listed = results.reduce((sum, item) => sum + item.files.length, 0);
    if (listed > maxResultFiles) throw new BoardError("invalid", `A result may list at most ${maxResultFiles} output files across its todos, and this one lists ${listed}.`);
    return { attempt: attempt(fields.attempt), result: { todos: results }, record: runRecord(fields.record, "record") };
}

function todoResult(value: unknown, path: string): TodoResult {
    const fields = object(value, path);
    const result: TodoResult = {
        output: nullable(fields.output, `${path}.output`, jsonFile),
        files: optional(fields.files, `${path}.files`, [], (item, itemPath) => array(item, itemPath, sha256, maxResultFiles)),
        error: nullable(fields.error, `${path}.error`, jobError),
    };
    if (result.error !== null && (result.output !== null || result.files.length > 0)) throw new BoardError("invalid", `${path} failed, so it has no output and no files.`);
    return result;
}

export function parseFailed(body: unknown): Failure {
    const fields = object(body, "the report");
    return { attempt: attempt(fields.attempt), error: jobError(fields.error, "error"), record: nullable(fields.record, "record", runRecord) };
}

function jobError(value: unknown, path: string): JobError {
    const fields = object(value, path);
    return { message: string(fields.message, `${path}.message`, 10_000), code: nullable(fields.code, `${path}.code`, (item, itemPath) => string(item, itemPath)), retryable: optional(fields.retryable, `${path}.retryable`, false, boolean) };
}

const accountRoles = ["user", "admin"] as const satisfies readonly AccountRole[];

export function parseCreateAccount(body: unknown): CreateAccountRequest {
    const fields = object(body, "the account");
    const account: CreateAccountRequest = { name: string(fields.name, "name"), email: email(fields.email, "email") };
    if (fields.role !== undefined && fields.role !== null) account.role = oneOf(fields.role, "role", accountRoles);
    return account;
}

export function parseUpdateAccount(body: unknown): UpdateAccountRequest {
    const fields = object(body, "the changes");
    const changes: UpdateAccountRequest = {};
    if (fields.name !== undefined && fields.name !== null) changes.name = string(fields.name, "name");
    if (fields.email !== undefined && fields.email !== null) changes.email = email(fields.email, "email");
    return changes;
}

export function parseSetup(body: unknown): SetupRequest {
    const fields = object(body, "the first admin");
    return { name: string(fields.name, "name"), email: email(fields.email, "email") };
}

export function parseSignIn(body: unknown): SignInRequest {
    const fields = object(body, "the sign-in");
    return { email: email(fields.email, "email"), password: string(fields.password, "password", 1000) };
}

/** `POST /sign-in/{provider}` and `POST /sign-in/{provider}/key`: the browser's verifier, a random secret of its own (CONTEXT.md, decision 67). */
export function parseSignInVerifier(body: unknown): string {
    const verifier = string(object(body, "the sign-in").verifier, "verifier", 200);
    if (verifier.length < verifierMinLength) throw new BoardError("invalid", `verifier must be a random secret of ${verifierMinLength} characters or more, which the browser keeps.`);
    return verifier;
}

/** An email, trimmed and in lower case, so that one user's can be found however it is typed. Only its shape is checked. */
function email(value: unknown, path: string): string {
    const trimmed = string(value, path, 254).trim().toLowerCase();
    if (!/^[^\s@]+@[^\s@]+$/.test(trimmed)) throw new BoardError("invalid", `${path} must be an email address.`);
    return trimmed;
}

export function parseSetAccountRole(body: unknown): SetAccountRoleRequest {
    return { role: oneOf(object(body, "the role").role, "role", accountRoles) };
}

export function parseCreateKey(body: unknown): CreateKeyRequest {
    const fields = object(body, "the key");
    const key: CreateKeyRequest = { role: oneOf(fields.role, "role", ["client", "worker", "account"] as const satisfies readonly Role[]), name: string(fields.name, "name") };
    if (fields.pool !== undefined && fields.pool !== null) key.pool = string(fields.pool, "pool");
    if (fields.pools !== undefined && fields.pools !== null) key.pools = [...new Set(array(fields.pools, "pools", (value, path) => string(value, path), 100))];
    return key;
}

export function parseCreatePool(body: unknown): CreatePoolRequest {
    const fields = object(body, "the pool");
    const pool: CreatePoolRequest = { name: string(fields.name, "name"), public: optional(fields.public, "public", false, boolean) };
    if (fields.ownerAccountId !== undefined && fields.ownerAccountId !== null) pool.ownerAccountId = string(fields.ownerAccountId, "ownerAccountId");
    return pool;
}

export function parseAddMember(body: unknown): AddMemberRequest {
    return { accountId: string(object(body, "the member").accountId, "accountId") };
}

/** The most a file may weigh: R2's limit for one object. */
export const maxFileBytes = 5 * 1024 ** 4;

export function parseUseJoinLink(body: unknown): UseJoinLinkRequest {
    const fields = object(body, "the join link");
    return { code: string(fields.code, "code"), machine: string(fields.machine, "machine") };
}

export function parsePairingRequest(body: unknown): PairingRequest {
    return { machine: string(object(body, "the pairing").machine, "machine") };
}

export function parseFindPairing(body: unknown): FindPairingRequest {
    return { code: string(object(body, "the pairing").code, "code", 50) };
}

/** A new peon, with the pools it serves; or a peon that takes another's place, whose pools it keeps. */
export function parseApprovePairing(body: unknown): ApprovePairingRequest {
    const fields = object(body, "the approval");
    const code = string(fields.code, "code", 50);
    const pools = [...new Set(optional(fields.pools, "pools", [], (value, path) => array(value, path, (item, itemPath) => string(item, itemPath), 100)))];
    const replaces = nullable(fields.replaces, "replaces", (value, path) => string(value, path));
    if (replaces === null) {
        if (pools.length === 0) throw new BoardError("invalid", "pools must name at least one pool for the peon to serve.");
        return { code, pools };
    }
    if (pools.length > 0) throw new BoardError("invalid", "A peon that takes another's place serves that one's pools: give no pools with replaces.");
    return { code, replaces };
}

export function parseUpload(body: unknown): UploadRequest {
    const fields = object(body, "the upload");
    return { sha256: sha256(fields.sha256, "sha256"), size: number(fields.size, "size", { integer: true, min: 0, max: maxFileBytes }) };
}

export function parseCompleteUpload(body: unknown): CompleteUploadRequest {
    const fields = object(body, "the parts");
    return {
        parts: array(fields.parts, "parts", (value, path) => {
            const part = object(value, path);
            // A store with no ETags is sent "" (UploadPlan.etags); OneDrive's parts are only limited by the file's size.
            return { partNumber: number(part.partNumber, `${path}.partNumber`, { integer: true, min: 1, max: 100_000 }), etag: part.etag === "" ? "" : string(part.etag, `${path}.etag`) };
        }, 100_000),
    };
}

const bucketPattern = /^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$/;

/** A bucket to connect as a pool's store: an S3 endpoint's origin, the bucket, and an access key. */
/** `PATCH /pools/{pool}/settings`: what is left out stays, and a null goes back to the server's default. */
export function parseUpdateSettings(body: unknown): UpdatePoolSettingsRequest {
    const fields = object(body, "the settings");
    const changes: UpdatePoolSettingsRequest = {};
    if (fields.clientAwaySeconds !== undefined) changes.clientAwaySeconds = nullable(fields.clientAwaySeconds, "clientAwaySeconds", clientAwaySeconds);
    if (fields.keepInputsSeconds !== undefined) changes.keepInputsSeconds = nullable(fields.keepInputsSeconds, "keepInputsSeconds", keepSeconds(0));
    if (fields.keepOutputsSeconds !== undefined) changes.keepOutputsSeconds = nullable(fields.keepOutputsSeconds, "keepOutputsSeconds", keepSeconds(keepOutputsMinSeconds));
    if (fields.keepModelFilesSeconds !== undefined) changes.keepModelFilesSeconds = nullable(fields.keepModelFilesSeconds, "keepModelFilesSeconds", keepSeconds(0));
    return changes;
}

/** How long a pool's store keeps files that nothing else names: whole seconds, from `min` to ten years. */
function keepSeconds(min: number): (value: unknown, path: string) => number {
    return (value, path) => number(value, path, { integer: true, min, max: keepMaxSeconds });
}

/** How long a job waits for its client once it has gone: whole seconds, from a minute to a week. */
function clientAwaySeconds(value: unknown, path: string): number {
    return number(value, path, { integer: true, min: clientAwayMinSeconds, max: clientAwayMaxSeconds });
}

const accountStoreKinds = ["onedrive", "googleDrive"] as const satisfies readonly AccountStoreKind[];

/** `POST /pools/{pool}/store/authorize`: which account to sign in to. */
export function parseAuthorizeStore(body: unknown): AuthorizeStoreRequest {
    const fields = object(body, "the sign-in");
    if (!(accountStoreKinds as readonly unknown[]).includes(fields.kind)) throw new BoardError("invalid", `kind must be one of ${accountStoreKinds.join(", ")}.`);
    return { kind: fields.kind as AccountStoreKind };
}

export function parseConnectStore(body: unknown): S3Credentials {
    const fields = object(body, "the store");
    const endpoint = new URL(url(fields.endpoint, "endpoint"));
    if (endpoint.pathname !== "/" || endpoint.search !== "" || endpoint.hash !== "" || endpoint.username !== "" || endpoint.password !== "") throw new BoardError("invalid", "endpoint must be the store's origin alone, such as https://host or https://host:port: the bucket goes in bucket.");
    const bucket = string(fields.bucket, "bucket", 63);
    if (!bucketPattern.test(bucket)) throw new BoardError("invalid", "bucket must be a bucket's name: 3 to 63 lowercase letters, digits, dots and hyphens, starting and ending with a letter or digit.");
    return {
        endpoint: endpoint.origin,
        bucket,
        accessKeyId: string(fields.accessKeyId, "accessKeyId"),
        secretAccessKey: string(fields.secretAccessKey, "secretAccessKey", 500),
        region: optional(fields.region, "region", "auto", (value, path) => string(value, path, 50)),
    };
}

export function parseAddModelVersion(body: unknown): NewModelVersion {
    const fields = object(body, "the model version");
    const files = array(fields.files, "files", modelFile, 100);
    if (files.length === 0) throw new BoardError("invalid", "files must name at least one file.");
    filePaths(files);
    const kinds = array(fields.kinds, "kinds", (value, path) => string(value, path));
    if (kinds.length === 0) throw new BoardError("invalid", "kinds must name at least one kind of job.");
    const defaults = (fields.defaults ?? null) as Json;
    if (JSON.stringify(defaults).length > 100_000) throw new BoardError("invalid", "defaults may be at most 100000 characters of JSON.");
    return {
        plugin: string(fields.plugin, "plugin"),
        pluginVersion: nullable(fields.pluginVersion, "pluginVersion", (value, path) => string(value, path, 50)),
        kinds,
        files,
        requirements: optional(fields.requirements, "requirements", {}, requirements),
        licence: nullable(fields.licence, "licence", (value, path) => string(value, path)),
        defaults,
        source: nullable(fields.source, "source", (value, path) => string(value, path, 1000)),
    };
}

export function parseSetCurrentVersion(body: unknown): number {
    return number(object(body, "the version").version, "version", { integer: true, min: 1 });
}

/** A page of jobs, as `GET /pools/{pool}/jobs?state=…&kind=…&model=…&tag=…&worker=…&before=…&limit=…` asks for it. */
export interface JobListQuery {
    states: JobState[] | null;
    /** The kind the jobs must be of; null for any job. */
    kind: string | null;
    /** The model the jobs must run with, by its name; null for any job. */
    model: string | null;
    /** The tags the jobs must all carry; empty for any job. */
    tags: string[];
    /** The worker the jobs must name, by its key's id; null for any job. */
    worker: string | null;
    before: string | null;
    limit: number;
}

const jobStates = ["queued", "leased", "running", "succeeded", "failed", "cancelled"] as const satisfies readonly JobState[];

export function parseJobListQuery(search: URLSearchParams): JobListQuery {
    const states = search.getAll("state").map((state) => oneOf(state, "state", jobStates));
    const limit = search.get("limit");
    return {
        states: states.length === 0 ? null : states,
        kind: nullable(search.get("kind"), "kind", (value, path) => string(value, path)),
        model: nullable(search.get("model"), "model", (value, path) => string(value, path)),
        tags: [...new Set(array(search.getAll("tag"), "tag", tag, maxTags))],
        worker: nullable(search.get("worker"), "worker", (value, path) => string(value, path)),
        before: search.get("before"),
        limit: limit === null ? 50 : number(Number(limit), "limit", { integer: true, min: 1, max: jobPageLimit }),
    };
}

/** `GET /pools/{pool}/stats?since=YYYY-MM-DD`: the first day to tally, counted since the epoch in UTC; null for every day. */
export function parseStatsQuery(search: URLSearchParams): { sinceDay: number | null } {
    const since = search.get("since");
    if (since === null) return { sinceDay: null };
    const day = dayNumber(since);
    if (day === null) throw new BoardError("invalid", `since must be a day, as YYYY-MM-DD: ${since}.`);
    return { sinceDay: day };
}

export function parseWorkerMessage(text: string): WorkerMessage {
    let body: unknown;
    try {
        body = JSON.parse(text);
    } catch {
        throw new BoardError("invalid", "A message must be JSON.");
    }
    const fields = object(body, "the message");
    switch (fields.type) {
        case "register":
            return {
                type: "register",
                // Left out by the workers from before todos, which spoke the first version.
                protocol: optional(fields.protocol, "protocol", 1, (value, path) => number(value, path, { integer: true, min: 1 })),
                workerVersion: string(fields.workerVersion, "workerVersion"),
                plugins: array(fields.plugins, "plugins", plugin),
                machine: machine(fields.machine, "machine"),
                loadedFiles: optional(fields.loadedFiles, "loadedFiles", [], (value, path) => array(value, path, sha256, 100)),
                filesOnDisk: optional(fields.filesOnDisk, "filesOnDisk", [], (value, path) => array(value, path, sha256, 100_000)),
                cache: nullable(fields.cache, "cache", cacheUse),
                downloadsModels: optional(fields.downloadsModels, "downloadsModels", true, boolean),
                servesPage: optional(fields.servesPage, "servesPage", false, boolean),
            };
        case "ready":
            return { type: "ready" };
        case "heartbeat":
            return {
                type: "heartbeat",
                job: nullable(fields.job, "job", (value, path) => {
                    const job = object(value, path);
                    return { id: string(job.id, `${path}.id`), attempt: attempt(job.attempt, `${path}.attempt`), progress: nullable(job.progress, `${path}.progress`, progress) };
                }),
                loadedFiles: optional(fields.loadedFiles, "loadedFiles", [], (value, path) => array(value, path, sha256, 100)),
                freeMemory: freeMemory(fields.freeMemory, "freeMemory"),
            };
        case "busy":
            return { type: "busy" };
        case "decline":
            return { type: "decline", jobId: string(fields.jobId, "jobId"), attempt: attempt(fields.attempt) };
        case "signal":
            return signal(fields);
        default:
            throw new BoardError("invalid", "type must be register, ready, heartbeat, busy, decline or signal.");
    }
}

/** The most a page's request may weigh as JSON: its changes are small, a plugin or a model by name. */
export const maxPageRequestLength = 64 * 1024;
/** The most a page's answer may weigh as JSON, in base64: a picture, or a big job's todos. */
export const maxPageAnswerLength = 16 * 1024 * 1024;
const maxPagePathLength = 4000;

export function parsePageRequest(body: unknown): PageRequest {
    const fields = object(body, "the page's request");
    if (typeof fields.path !== "string" || fields.path.length > maxPagePathLength) throw new BoardError("invalid", `path must be a string of at most ${maxPagePathLength} characters.`);
    return { method: oneOf(fields.method, "method", pageMethods), path: fields.path, body: (fields.body ?? null) as Json };
}

export function parsePageAnswer(body: unknown): PageAnswer {
    const fields = object(body, "the page's answer");
    if (typeof fields.body !== "string") throw new BoardError("invalid", "body must be a string, the answer's bytes in base64.");
    return { status: number(fields.status, "status", { integer: true, min: 200, max: 599 }), contentType: nullable(fields.contentType, "contentType", (value, path) => string(value, path)), body: fields.body };
}

/** What a client sends over its connection to the pool (`GET /pools/{pool}/events`): the jobs it follows, and signals for the workers of those it serves. */
export function parseClientMessage(text: string): ClientMessage {
    let body: unknown;
    try {
        body = JSON.parse(text);
    } catch {
        throw new BoardError("invalid", "A message must be JSON.");
    }
    const fields = object(body, "the message");
    switch (fields.type) {
        case "follow":
            return { type: "follow", jobs: array(fields.jobs, "jobs", string, maxFollowedAtOnce), serve: optional(fields.serve, "serve", false, boolean) };
        case "unfollow":
            return { type: "unfollow", jobs: array(fields.jobs, "jobs", string, maxFollowedAtOnce) };
        case "signal":
            return signal(fields);
        default:
            throw new BoardError("invalid", "type must be follow, unfollow or signal.");
    }
}

/** The most a signal's own JSON may weigh: enough for a connection's description, with its candidates. */
export const maxSignalLength = 64 * 1024;

function signal(fields: Record<string, unknown>): Signal {
    if (fields.signal === undefined || JSON.stringify(fields.signal).length > maxSignalLength) throw new BoardError("invalid", `signal must be JSON of at most ${maxSignalLength} characters.`);
    return { type: "signal", jobId: string(fields.jobId, "jobId"), attempt: attempt(fields.attempt), signal: fields.signal as Json };
}

/** Parses a request's JSON body, refusing one over `maxLength` characters. */
export async function readJson(request: Request, maxLength = 1 << 20): Promise<unknown> {
    const text = await request.text();
    if (text.length > maxLength) throw new BoardError("tooLarge", `A request's JSON may be at most ${maxLength} characters: files go by hash, never inside JSON.`);
    try {
        return JSON.parse(text);
    } catch {
        throw new BoardError("invalid", "The body must be JSON.");
    }
}

function requirements(value: unknown, path: string): Requirements {
    const fields = object(value, path);
    for (const name of Object.keys(fields)) if (!["gpu", "vramGb", "ramGb"].includes(name)) throw new BoardError("invalid", `${path}.${name} isn't a requirement the server knows: use gpu, vramGb or ramGb.`);
    const result: Requirements = {};
    if (fields.gpu !== undefined) result.gpu = array(fields.gpu, `${path}.gpu`, (item, itemPath) => string(item, itemPath));
    if (fields.vramGb !== undefined) result.vramGb = number(fields.vramGb, `${path}.vramGb`, { min: 0 });
    if (fields.ramGb !== undefined) result.ramGb = number(fields.ramGb, `${path}.ramGb`, { min: 0 });
    return result;
}

function priority(value: unknown, path: string): Priority {
    const fields = object(value, path);
    return { class: oneOf(fields.class, `${path}.class`, ["interactive", "batch"] as const), value: optional(fields.value, `${path}.value`, 0, (item, itemPath) => number(item, itemPath, { integer: true })) };
}

function progress(value: unknown, path: string): Progress {
    const fields = object(value, path);
    return {
        stage: nullable(fields.stage, `${path}.stage`, (item, itemPath) => string(item, itemPath)),
        step: nullable(fields.step, `${path}.step`, (item, itemPath) => number(item, itemPath, { min: 0 })),
        steps: nullable(fields.steps, `${path}.steps`, (item, itemPath) => number(item, itemPath, { min: 0 })),
        message: nullable(fields.message, `${path}.message`, (item, itemPath) => string(item, itemPath, 10_000)),
        preview: nullable(fields.preview, `${path}.preview`, sha256),
        todo: nullable(fields.todo, `${path}.todo`, (item, itemPath) => number(item, itemPath, { integer: true, min: 1 })),
        todos: nullable(fields.todos, `${path}.todos`, (item, itemPath) => number(item, itemPath, { integer: true, min: 1 })),
    };
}

function runRecord(value: unknown, path: string): RunRecord {
    const fields = object(value, path);
    return {
        plugin: string(fields.plugin, `${path}.plugin`),
        pluginVersion: nullable(fields.pluginVersion, `${path}.pluginVersion`, (item, itemPath) => string(item, itemPath, 50)),
        workerVersion: string(fields.workerVersion, `${path}.workerVersion`),
        model: nullable(fields.model, `${path}.model`, (item, itemPath) => {
            const model = object(item, itemPath);
            return { id: string(model.id, `${itemPath}.id`), files: optional(model.files, `${itemPath}.files`, [], (files, filesPath) => array(files, filesPath, sha256)) };
        }),
        timings: optional(fields.timings, `${path}.timings`, {}, (item, itemPath) => {
            const timings = object(item, itemPath);
            return Object.fromEntries(Object.entries(timings).map(([name, milliseconds]) => [name, number(milliseconds, `${itemPath}.${name}`, { min: 0 })]));
        }),
        transfer: nullable(fields.transfer, `${path}.transfer`, transferRecord),
    };
}

const transferPaths = ["local", "internet", "store"] as const satisfies readonly TransferPath[];

function transferRecord(value: unknown, path: string): TransferRecord {
    const fields = object(value, path);
    const way = (item: unknown, itemPath: string) => oneOf(item, itemPath, transferPaths);
    return { inputs: nullable(fields.inputs, `${path}.inputs`, way), outputs: nullable(fields.outputs, `${path}.outputs`, way) };
}

function plugin(value: unknown, path: string): Plugin {
    const fields = object(value, path);
    const declared: Plugin = { name: string(fields.name, `${path}.name`), version: string(fields.version, `${path}.version`, 50), kinds: array(fields.kinds, `${path}.kinds`, (item, itemPath) => string(item, itemPath)) };
    const roles = nullable(fields.roles, `${path}.roles`, (item, itemPath) => array(item, itemPath, pluginRole, 50));
    return roles === null ? declared : { ...declared, roles };
}

/** A role of a plugin's model files, as the worker describes it: checked for its shape only, since the server knows nothing about AI. */
function pluginRole(value: unknown, path: string): PluginRole {
    const fields = object(value, path);
    return {
        role: string(fields.role, `${path}.role`, 100),
        about: string(fields.about, `${path}.about`, 300),
        required: boolean(fields.required, `${path}.required`),
        patterns: array(fields.patterns, `${path}.patterns`, (item, itemPath) => string(item, itemPath, 200), 50),
    };
}

function cacheUse(value: unknown, path: string): CacheUse {
    const fields = object(value, path);
    return { usedBytes: number(fields.usedBytes, `${path}.usedBytes`, { integer: true, min: 0 }), budgetBytes: number(fields.budgetBytes, `${path}.budgetBytes`, { integer: true, min: 0 }) };
}

function modelFile(value: unknown, path: string): ModelFile {
    const fields = object(value, path);
    return {
        role: string(fields.role, `${path}.role`, 100),
        sha256: sha256(fields.sha256, `${path}.sha256`),
        size: number(fields.size, `${path}.size`, { integer: true, min: 0, max: maxFileBytes }),
        url: nullable(fields.url, `${path}.url`, url),
        path: nullable(fields.path, `${path}.path`, (value, at) => string(value, at, maxModelFilePathLength)),
    };
}

/**
 * A version's files' paths in its folder on the peon (CONTEXT.md, decision 54): every file has one, or none does, as in a
 * version added before files had names; each stays inside the folder on every system, and no two are the same but for case.
 */
function filePaths(files: readonly ModelFile[]): void {
    const unnamed = files.findIndex((file) => file.path === null);
    if (unnamed < 0) {
        const problems = modelFilePathsProblems(files.map((file) => file.path!));
        const index = problems.findIndex((problem) => problem !== null);
        if (index >= 0) throw new BoardError("invalid", `files[${index}].path, ${JSON.stringify(files[index]!.path)}: ${problems[index]}`);
    } else if (files.some((file) => file.path !== null)) {
        throw new BoardError("invalid", `files[${unnamed}].path is missing: give every file of a version its path, or none.`);
    }
}

function url(value: unknown, path: string): string {
    const text = string(value, path, 2000);
    let parsed: URL;
    try {
        parsed = new URL(text);
    } catch {
        throw new BoardError("invalid", `${path} must be an http or https URL.`);
    }
    if (parsed.protocol !== "https:" && parsed.protocol !== "http:") throw new BoardError("invalid", `${path} must be an http or https URL.`);
    return text;
}

function machine(value: unknown, path: string): Machine {
    const fields = object(value, path);
    return { gpus: array(fields.gpus, `${path}.gpus`, gpu), ramTotalGb: number(fields.ramTotalGb, `${path}.ramTotalGb`, { min: 0 }), ramFreeGb: number(fields.ramFreeGb, `${path}.ramFreeGb`, { min: 0 }) };
}

function gpu(value: unknown, path: string): Gpu {
    const fields = object(value, path);
    return {
        name: string(fields.name, `${path}.name`),
        backends: array(fields.backends, `${path}.backends`, (item, itemPath) => string(item, itemPath)),
        vramTotalGb: number(fields.vramTotalGb, `${path}.vramTotalGb`, { min: 0 }),
        vramFreeGb: nullable(fields.vramFreeGb, `${path}.vramFreeGb`, (item, itemPath) => number(item, itemPath, { min: 0 })),
    };
}

function freeMemory(value: unknown, path: string): FreeMemory {
    const fields = object(value, path);
    return { ramGb: number(fields.ramGb, `${path}.ramGb`, { min: 0 }), vramGb: array(fields.vramGb, `${path}.vramGb`, (item, itemPath) => nullable(item, itemPath, (free, freePath) => number(free, freePath, { min: 0 }))) };
}

function attempt(value: unknown, path = "attempt"): number {
    return number(value, path, { integer: true, min: 1 });
}

function object(value: unknown, path: string): Record<string, unknown> {
    if (typeof value !== "object" || value === null || Array.isArray(value)) throw new BoardError("invalid", `${path} must be an object.`);
    return value as Record<string, unknown>;
}

function string(value: unknown, path: string, maxLength = 200): string {
    if (typeof value !== "string" || value.length === 0) throw new BoardError("invalid", `${path} must be a non-empty string.`);
    if (value.length > maxLength) throw new BoardError("invalid", `${path} may be at most ${maxLength} characters.`);
    return value;
}

function number(value: unknown, path: string, limits: { integer?: boolean; min?: number; max?: number }): number {
    if (typeof value !== "number" || !Number.isFinite(value)) throw new BoardError("invalid", `${path} must be a number.`);
    if (limits.integer === true && !Number.isInteger(value)) throw new BoardError("invalid", `${path} must be a whole number.`);
    if (limits.min !== undefined && value < limits.min) throw new BoardError("invalid", `${path} must be at least ${limits.min}.`);
    if (limits.max !== undefined && value > limits.max) throw new BoardError("invalid", `${path} may be at most ${limits.max}.`);
    return value;
}

function boolean(value: unknown, path: string): boolean {
    if (typeof value !== "boolean") throw new BoardError("invalid", `${path} must be true or false.`);
    return value;
}

function sha256(value: unknown, path: string): Sha256 {
    if (typeof value !== "string" || !isSha256(value)) throw new BoardError("invalid", `${path} must be a sha256: 64 lowercase hex digits.`);
    return value;
}

function oneOf<T extends string>(value: unknown, path: string, options: readonly T[]): T {
    if (typeof value !== "string" || !(options as readonly string[]).includes(value)) throw new BoardError("invalid", `${path} must be one of ${options.join(", ")}.`);
    return value as T;
}

function array<T>(value: unknown, path: string, item: (value: unknown, path: string) => T, maxItems = 1000): T[] {
    if (!Array.isArray(value)) throw new BoardError("invalid", `${path} must be an array.`);
    if (value.length > maxItems) throw new BoardError("invalid", `${path} may hold at most ${maxItems} items.`);
    return value.map((element, index) => item(element, `${path}[${index}]`));
}

/** A field that may be left out, which gives it its default. */
function optional<T>(value: unknown, path: string, fallback: T, parse: (value: unknown, path: string) => T): T {
    return value === undefined ? fallback : parse(value, path);
}

/** A field that may be null or left out, which both give null. */
function nullable<T>(value: unknown, path: string, parse: (value: unknown, path: string) => T): T | null {
    return value === undefined || value === null ? null : parse(value, path);
}
