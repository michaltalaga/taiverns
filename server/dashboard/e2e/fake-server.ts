// The server's API, as one tAIvern with one finished quest whose loot is a picture, which a peon ran, a history of quests
// that different peons ran, and peons of different machines that take turns at quests: answered in the browser, so that
// the dashboard's production build is tested alone. Whatever else a page asks for is answered "not found".

import type { Page, Route } from "@playwright/test";
import type { BoardView, ErrorResponse, Job, JobFilters, JobPage, JobState, JobSummary, Key, Me, Member, Pool, WorkerActivity, WorkerStatus } from "@taiverns/shared";
import { createHash } from "node:crypto";
import { picture } from "./picture";

const created = "2026-12-01T12:00:00.000Z";
const ended = "2026-12-01T12:01:00.000Z";
const kept = "2099-01-01T00:00:00.000Z";
const pictureHash = createHash("sha256").update(picture).digest("hex");

const pool: Pool = { id: "pool-1", name: "My tAIvern", ownerAccountId: "account-1", public: false, createdAt: created };
const accountKey: Key = { id: "key-1", accountId: "account-1", role: "account", name: "my password", pool: null, pools: null, createdAt: created, revokedAt: null, signedInWith: null };
/** The peon that ran the finished quest. */
export const peon: Key = { id: "key-2", accountId: "account-1", role: "worker", name: "my-peon", pool: null, pools: [pool.id], createdAt: created, revokedAt: null, signedInWith: null };
const questGiver: Key = { id: "key-3", accountId: "account-1", role: "client", name: "my-project", pool: pool.id, pools: null, createdAt: created, revokedAt: null, signedInWith: null };
const me: Me = { role: "account", admin: false, account: { id: "account-1", name: "my-user", email: "my-user@example.test", role: "user", createdAt: created, deletedAt: null }, key: accountKey, pools: [pool.id] };
const members: Member[] = [{ accountId: "account-1", name: "my-user", joinedAt: created, deletedAt: null }];

const job: Job = {
    id: "job-1",
    pool: pool.id,
    accountId: "account-1",
    keyId: questGiver.id,
    kind: "image.generate",
    todos: [{ input: null, files: [] }],
    model: null,
    modelVersion: null,
    requirements: {},
    priority: { class: "batch", value: 0 },
    timeoutSeconds: null,
    maxAttempts: 2,
    idempotencyKey: null,
    tags: [],
    clientAwaySeconds: null,
    state: "succeeded",
    worker: null,
    leaseExpiresAt: null,
    progress: null,
    result: { todos: [{ output: null, files: [pictureHash], error: null }] },
    error: null,
    waiting: null,
    attempts: [{ number: 1, worker: peon.id, leasedAt: created, endedAt: ended, outcome: "succeeded", error: null, record: null }],
    createdAt: created,
    updatedAt: ended,
    endedAt: ended,
    keptUntil: { inputs: kept, outputs: kept },
};

/** The finished quest as a row of the board: its peon no longer holds it, and ran its last try. */
const { id, accountId, keyId, kind, model, modelVersion, requirements, priority, tags, state, maxAttempts, progress, error, waiting, createdAt, updatedAt, endedAt } = job;
const finished: JobSummary = { id, accountId, keyId, kind, model, modelVersion, requirements, priority, tags, todoCount: job.todos.length, state, worker: null, lastWorker: peon.id, attemptCount: job.attempts.length, maxAttempts, progress, error, waiting, createdAt, updatedAt, endedAt };

/** A peon's key, and the GPUs (each by its memory) of the machine it runs on. */
interface Machine {
    key: Key;
    vramGb: number[];
}

const machine = (id: string, name: string, vramGb: number[]): Machine => ({ key: { ...peon, id, name }, vramGb });
/** The peons, from the most GPU memory to the least, and one that has gone offline. */
export const machines: Machine[] = [
    machine("key-4", "big-peon", [24]),
    machine("key-5", "twin-peon", [8, 8]),
    { key: peon, vramGb: [12] },
    machine("key-6", "laptop-peon", []),
];
const offlineMachine = machine("key-7", "old-peon", [48]);

/** What each peon is doing, turn by turn: they take turns at quests, and the board lists them by that. */
const activities: WorkerActivity[][] = [
    ["working", "idle", "busy", "idle"],
    ["idle", "working", "idle", "working"],
];

function workerStatus({ key, vramGb }: Machine, activity: WorkerActivity): WorkerStatus {
    return {
        id: key.id,
        accountId: key.accountId,
        activity,
        version: "1.0.0",
        plugins: [{ name: "my-plugin", version: "1.2", kinds: ["image.generate"] }],
        machine: { gpus: vramGb.map((vram) => ({ name: "my-gpu", backends: ["cuda"], vramTotalGb: vram, vramFreeGb: vram / 2 })), ramTotalGb: 32, ramFreeGb: 16 },
        loadedModel: null,
        modelsOnDisk: [],
        filesOnDisk: 0,
        cache: null,
        job: null,
        readySince: activity === "idle" ? created : null,
        lastSeenAt: ended,
        stats: { succeeded: 1, failed: 0, lost: 0, averageMs: 60_000 },
    };
}

const activityOrder: WorkerActivity[] = ["working", "idle", "busy", "connecting", "offline"];

/** The board at a turn: its peons in the server's own order, by what each is doing. */
function board(turn: number): BoardView {
    const now = activities[turn % activities.length]!;
    const workers = [...machines.map((each, index) => workerStatus(each, now[index]!)), workerStatus(offlineMachine, "offline")];
    workers.sort((a, b) => activityOrder.indexOf(a.activity) - activityOrder.indexOf(b.activity));
    return { counts: { queued: 0, leased: 0, running: 0, succeeded: 1, failed: 0, cancelled: 0 }, lastDay: { succeeded: 1, failed: 0, cancelled: 0 }, workers, active: [], queued: [], recent: [finished] };
}

/** A quest of the history, posted and ended a minute apart, `minutes` before the finished one, which `peon` ran. */
function pastQuest(id: string, minutes: number, peon: Key, state: JobState, change: Partial<JobSummary> = {}): JobSummary {
    const at = (offset: number) => new Date(Date.parse(created) - (minutes - offset) * 60_000).toISOString();
    const failure = state === "failed" ? { code: "outOfMemory", message: "The GPU ran out of memory.", retryable: false } : null;
    return { ...finished, id, state, lastWorker: peon.id, error: failure, createdAt: at(0), updatedAt: at(1), endedAt: at(1), ...change };
}

/** A quest a peon is on now, posted a minute after the finished one ended, and its progress. */
const inProgress: JobSummary = { ...finished, id: "job-0", kind: "mesh.generate", state: "running", worker: machines[1]!.key.id, lastWorker: machines[1]!.key.id, progress: { step: 12, steps: 30, stage: "sample", message: null, preview: null, todo: null, todos: null }, createdAt: ended, updatedAt: ended, endedAt: null };

/** The tAIvern's history, newest first: a quest in progress, the finished one, and those before it, of several kinds, which each of three peons ran. */
export const history: JobSummary[] = [
    inProgress,
    finished,
    pastQuest("job-2", 10, machines[0]!.key, "succeeded", { kind: "image.edit", model: "my-image-model", modelVersion: 2, tags: ["my-project"] }),
    pastQuest("job-3", 20, machines[1]!.key, "failed", { kind: "mesh.reconstruct", model: "my-mesh-model", modelVersion: 1 }),
    pastQuest("job-4", 30, peon, "succeeded", { model: "my-image-model", modelVersion: 1, tags: ["my-project"] }),
    pastQuest("job-5", 40, machines[0]!.key, "succeeded", { kind: "mesh.rig", tags: ["another-project"] }),
];

/** A page of the history, as `GET /pools/{pool}/jobs` lists it: by state, kind, model, tag and the peon that ran each quest. */
function jobPage(search: URLSearchParams): JobPage {
    const states = search.getAll("state");
    const tags = search.getAll("tag");
    const [kind, model, worker] = ["kind", "model", "worker"].map((name) => search.get(name));
    const jobs = history.filter((quest) =>
        (states.length === 0 || states.includes(quest.state)) &&
        (kind === null || quest.kind === kind) &&
        (model === null || quest.model === model) &&
        tags.every((tag) => quest.tags.includes(tag)) &&
        (worker === null || quest.lastWorker === worker)
    );
    return { jobs, next: null };
}

/** The kinds, models and tags of the history, each once and in order, as `GET /pools/{pool}/job-filters` names them. */
function jobFilters(): JobFilters {
    const each = (values: (string | null)[]) => [...new Set(values.filter((value) => value !== null))].sort();
    return { kinds: each(history.map((quest) => quest.kind)), models: each(history.map((quest) => quest.model)), tags: each(history.flatMap((quest) => quest.tags)) };
}

const answers = new Map<string, unknown>([
    ["/me", me],
    ["/pools", [pool]],
    [`/pools/${pool.id}`, pool],
    [`/pools/${pool.id}/members`, members],
    [`/pools/${pool.id}/keys`, [...machines.map((each) => each.key), offlineMachine.key, questGiver]],
    [`/pools/${pool.id}/join-links`, []],
    [`/pools/${pool.id}/jobs/${job.id}`, job],
]);

async function answer(route: Route): Promise<void> {
    const url = new URL(route.request().url());
    const path = url.pathname;
    if (path === `/pools/${pool.id}/files/${pictureHash}`) return route.fulfill({ body: picture, contentType: "application/octet-stream" });
    if (path === `/pools/${pool.id}/jobs`) return route.fulfill({ json: jobPage(url.searchParams) });
    if (path === `/pools/${pool.id}/job-filters`) return route.fulfill({ json: jobFilters() });
    const json = answers.get(path);
    if (json !== undefined) return route.fulfill({ json });
    const notFound: ErrorResponse = { error: { code: "notFound", message: `Nothing at ${path}.` } };
    return route.fulfill({ status: 404, json: notFound });
}

/** Signs in, as a browser that kept its password, and answers the API from here on. */
async function signIn(page: Page): Promise<void> {
    await page.addInitScript(() => localStorage.setItem("taiverns.key", "my-password"));
    for (const pattern of ["**/me", "**/pools", "**/pools/**"]) await page.route(pattern, answer);
}

/** Signs in and opens the quest's page. */
export async function openQuest(page: Page): Promise<void> {
    await signIn(page);
    await page.goto(`/#/pools/${pool.id}/jobs/${job.id}`);
}

/**
 * Signs in and opens the tAIvern's Peons tab, at a fixed time, so that how long ago each peon was heard from stays the
 * same. The board shows the peons at their first turn until `takeTurns` moves them on to the next.
 */
export async function openPeons(page: Page): Promise<{ takeTurns: () => void }> {
    let turn = 0;
    await page.clock.setFixedTime(new Date(Date.parse(ended) + 60_000));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: board(turn) }));
    await page.goto(`/#/pools/${pool.id}/workers`);
    return { takeTurns: () => (turn += 1) };
}

/** Signs in and opens the tAIvern's board, at a fixed time, so that how long ago the quest ended stays the same. */
export async function openBoard(page: Page): Promise<void> {
    await page.clock.setFixedTime(new Date(Date.parse(ended) + 60_000));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: board(0) }));
    await page.goto(`/#/pools/${pool.id}`);
}

/** Signs in and opens the tAIvern's History tab, at a fixed time, so that how long ago each quest ended stays the same. */
export async function openHistory(page: Page): Promise<void> {
    await page.clock.setFixedTime(new Date(Date.parse(ended) + 60_000));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: board(0) }));
    await page.goto(`/#/pools/${pool.id}/jobs`);
}
