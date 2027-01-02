// The server's API, as one tAIvern with one finished quest whose loot is a picture, which a peon ran, another whose loot is sounds, another whose loot is a film, a history of quests
// that different peons ran, peons of different machines that take turns at quests, and the tallies of a month of their
// runs: answered in the browser, so that the dashboard's production build is tested alone. Whatever else a page asks for
// is answered "not found".

import type { Page, Route } from "@playwright/test";
import type { ApprovePairingRequest, AttemptOutcome, BoardView, ErrorResponse, Job, JobFilters, JobPage, JobState, JobSummary, Key, Me, Member, ModelRef, PageAnswer, PageRequest, Pairing, Pool, PoolStats, StatsTally, WorkerActivity, WorkerStatus } from "@taiverns/shared";
import { createHash } from "node:crypto";
import { picture } from "./picture";
import { sounds } from "./sound";
import { film } from "./video";

const created = "2026-12-01T12:00:00.000Z";
/** When its peon took the finished quest, after it waited in line: it was processed from here until it ended. */
const started = "2026-12-01T12:00:15.000Z";
const ended = "2026-12-01T12:01:00.000Z";
/** The time the pages are opened at: a minute after the finished quest ended. */
export const now = Date.parse(ended) + 60_000;
const kept = "2099-01-01T00:00:00.000Z";
const pictureHash = createHash("sha256").update(picture).digest("hex");
const soundsByHash = new Map(sounds.map((sound) => [createHash("sha256").update(sound.bytes).digest("hex"), sound.bytes]));
const filmHash = createHash("sha256").update(film).digest("hex");

export const pool: Pool = { id: "pool-1", name: "My tAIvern", ownerAccountId: "account-1", public: false, createdAt: created };
const accountKey: Key = { id: "key-1", accountId: "account-1", role: "account", name: "my password", pool: null, pools: null, createdAt: created, revokedAt: null, signedInWith: null };
/** The peon that ran the finished quest. */
export const peon: Key = { id: "key-2", accountId: "account-1", role: "worker", name: "my-peon", pool: null, pools: [pool.id], createdAt: created, revokedAt: null, signedInWith: null };
/** The quest giver that posted every quest. */
export const questGiver: Key = { id: "key-3", accountId: "account-1", role: "client", name: "my-project", pool: pool.id, pools: null, createdAt: created, revokedAt: null, signedInWith: null };
const me: Me = { role: "account", admin: false, account: { id: "account-1", name: "my-user", email: "my-user@example.test", role: "user", createdAt: created, deletedAt: null }, key: accountKey, pools: [pool.id] };
const members: Member[] = [{ accountId: "account-1", name: "my-user", joinedAt: created, deletedAt: null }];

/** The finished quest, whose loot is a picture. */
export const job: Job = {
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
    attempts: [{ number: 1, worker: peon.id, leasedAt: started, endedAt: ended, outcome: "succeeded", error: null, record: { plugin: "my-plugin", pluginVersion: "1.2", workerVersion: "1.0.0", model: null, timings: { download: 2_000, load: 18_000, run: 22_000, upload: 3_000 }, transfer: null } }],
    createdAt: created,
    updatedAt: ended,
    startedAt: started,
    endedAt: ended,
    keptUntil: { inputs: kept, outputs: kept },
};

/** A finished quest like it, whose loot is a sound for each todo, in each format. */
const soundJob: Job = { ...job, id: "job-7", kind: "sound.generate", todos: sounds.map(() => ({ input: null, files: [] })), result: { todos: [...soundsByHash.keys()].map((hash) => ({ output: null, files: [hash], error: null })) } };

/** A finished quest like it, whose loot is a film. */
const filmJob: Job = { ...job, id: "job-8", kind: "video.render", result: { todos: [{ output: null, files: [filmHash], error: null }] } };

/** The finished quest as a row of the board: its peon no longer holds it, and ran its last try. */
const { id, accountId, keyId, kind, model, modelVersion, requirements, priority, tags, state, maxAttempts, progress, error, waiting, createdAt, updatedAt, startedAt, endedAt } = job;
const finished: JobSummary = { id, accountId, keyId, kind, model, modelVersion, requirements, priority, tags, todoCount: job.todos.length, state, worker: null, lastWorker: peon.id, attemptCount: job.attempts.length, maxAttempts, progress, error, waiting, createdAt, updatedAt, startedAt, endedAt };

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

export function workerStatus({ key, vramGb }: Machine, activity: WorkerActivity): WorkerStatus {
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
        servesPage: true,
        stats: { succeeded: 1, failed: 0, lost: 0, averageMs: 60_000 },
    };
}

const activityOrder: WorkerActivity[] = ["working", "idle", "busy", "connecting", "offline"];

/** The board at a turn: its peons in the server's own order, by what each is doing. */
export function board(turn: number): BoardView {
    const doing = activities[turn % activities.length]!;
    const workers = [...machines.map((each, index) => workerStatus(each, doing[index]!)), workerStatus(offlineMachine, "offline")];
    workers.sort((a, b) => activityOrder.indexOf(a.activity) - activityOrder.indexOf(b.activity));
    return { counts: { queued: 0, leased: 0, running: 0, succeeded: 1, failed: 0, cancelled: 0 }, lastDay: { succeeded: 1, failed: 0, cancelled: 0 }, workers, active: [], queued: [], recent: [finished] };
}

/** A quest of the history, posted and ended a minute apart, `minutes` before the finished one, which `peon` took after it waited `waitedSeconds` in line. */
function pastQuest(id: string, minutes: number, peon: Key, state: JobState, waitedSeconds: number, change: Partial<JobSummary> = {}): JobSummary {
    const at = (offset: number) => new Date(Date.parse(created) - (minutes - offset) * 60_000).toISOString();
    const failure = state === "failed" ? { code: "outOfMemory", message: "The GPU ran out of memory.", retryable: false } : null;
    return { ...finished, id, state, lastWorker: peon.id, error: failure, createdAt: at(0), updatedAt: at(1), startedAt: at(waitedSeconds / 60), endedAt: at(1), ...change };
}

/** A quest a peon is on now, posted a minute after the finished one ended and taken 20 s later, and its progress. */
const inProgress: JobSummary = { ...finished, id: "job-0", kind: "mesh.generate", state: "running", worker: machines[1]!.key.id, lastWorker: machines[1]!.key.id, progress: { step: 12, steps: 30, stage: "sample", message: null, preview: null, todo: null, todos: null }, createdAt: ended, updatedAt: ended, startedAt: new Date(Date.parse(ended) + 20_000).toISOString(), endedAt: null };

/** The tAIvern's history, newest first: a quest in progress, the finished one, and those before it, of several kinds, which each of three peons ran. */
export const history: JobSummary[] = [
    inProgress,
    finished,
    pastQuest("job-2", 10, machines[0]!.key, "succeeded", 48, { kind: "image.edit", model: "my-image-model", modelVersion: 2, tags: ["landing-page"] }),
    pastQuest("job-3", 20, machines[1]!.key, "failed", 30, { kind: "mesh.reconstruct", model: "my-mesh-model", modelVersion: 1 }),
    pastQuest("job-4", 30, peon, "succeeded", 15, { model: "my-image-model", modelVersion: 1, tags: ["landing-page"] }),
    pastQuest("job-5", 40, machines[0]!.key, "succeeded", 5, { kind: "mesh.rig", tags: ["game-assets"] }),
    pastQuest("job-6", 50, machines[1]!.key, "succeeded", 5, { kind: "music.generate", model: "my-music-model", modelVersion: 1 }),
    pastQuest(soundJob.id, 60, peon, "succeeded", 5, { kind: soundJob.kind, tags: ["game-assets"] }),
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

/** The day the tests run on, as the stats count days: the finished quest's. */
export const today = ended.slice(0, 10);

const imageModel: ModelRef = { name: "my-image-model", version: 2 };
const meshModel: ModelRef = { name: "my-mesh-model", version: 1 };

/** Runs that ended alike on the day `daysAgo` before today: of a kind and model, by a peon (by its name), from the quest giver unless another is named. */
function tally(daysAgo: number, kind: string, model: ModelRef | null, peonName: string, outcome: AttemptOutcome, attempts: number, todos: number, ms: number, keyId = questGiver.id): StatsTally {
    const day = new Date(Date.parse(`${today}T00:00:00Z`) - daysAgo * 24 * 60 * 60 * 1000).toISOString().slice(0, 10);
    const worker = [...machines, offlineMachine].find((each) => each.key.name === peonName)!.key.id;
    return { day, kind, model, keyId, worker, outcome, attempts, todos, ms };
}

/**
 * The tAIvern's runs: a week of pictures made and edited, and meshes, on three peons, from two quest givers, some failed,
 * lost or cancelled; and runs long before, on a peon gone offline, which only all time shows. On each peon, a picture
 * made takes its own time: 20 s on big-peon, 30 s on twin-peon, 45 s on my-peon.
 */
export const tallies: StatsTally[] = [
    tally(0, "image.generate", imageModel, "big-peon", "succeeded", 6, 6, 6 * 20_000),
    tally(0, "image.generate", imageModel, "my-peon", "succeeded", 2, 4, 2 * 45_000),
    tally(0, "image.edit", imageModel, "big-peon", "succeeded", 3, 3, 3 * 12_000, "key-8"),
    tally(1, "image.generate", imageModel, "twin-peon", "succeeded", 4, 4, 4 * 30_000),
    tally(1, "image.generate", imageModel, "twin-peon", "failed", 1, 1, 8_000),
    tally(2, "mesh.generate", meshModel, "big-peon", "succeeded", 2, 2, 2 * 180_000),
    tally(2, "mesh.generate", meshModel, "my-peon", "lost", 1, 1, 61_000),
    tally(3, "image.generate", imageModel, "big-peon", "succeeded", 5, 10, 5 * 20_000),
    tally(4, "image.generate", imageModel, "my-peon", "succeeded", 1, 1, 45_000),
    tally(4, "image.generate", imageModel, "my-peon", "cancelled", 1, 1, 10_000),
    tally(6, "image.edit", imageModel, "big-peon", "succeeded", 2, 2, 2 * 12_000, "key-8"),
    tally(12, "test.echo", null, "twin-peon", "succeeded", 3, 3, 3 * 1_000),
    tally(60, "image.generate", imageModel, "old-peon", "succeeded", 4, 4, 4 * 15_000),
];

/** The tallies from the day `since` on, or all of them, as `GET /pools/{pool}/stats` answers. */
function stats(since: string | null): PoolStats {
    return { tallies: tallies.filter((each) => since === null || each.day >= since) };
}

/** Another quest giver, which edits pictures. */
const otherQuestGiver: Key = { ...questGiver, id: "key-8", name: "my-editor" };

const answers = new Map<string, unknown>([
    ["/me", me],
    ["/pools", [pool]],
    [`/pools/${pool.id}`, pool],
    [`/pools/${pool.id}/members`, members],
    [`/pools/${pool.id}/keys`, [...machines.map((each) => each.key), offlineMachine.key, questGiver, otherQuestGiver]],
    [`/pools/${pool.id}/join-links`, []],
    [`/pools/${pool.id}/jobs/${job.id}`, job],
    [`/pools/${pool.id}/jobs/${soundJob.id}`, soundJob],
    [`/pools/${pool.id}/jobs/${filmJob.id}`, filmJob],
]);

async function answer(route: Route): Promise<void> {
    const url = new URL(route.request().url());
    const path = url.pathname;
    if (path === `/pools/${pool.id}/files/${pictureHash}`) return route.fulfill({ body: picture, contentType: "application/octet-stream" });
    if (path === `/pools/${pool.id}/files/${filmHash}`) return route.fulfill({ body: film, contentType: "application/octet-stream" });
    const sound = soundsByHash.get(path.slice(path.lastIndexOf("/") + 1));
    if (sound !== undefined) return route.fulfill({ body: sound, contentType: "application/octet-stream" });
    if (path === `/pools/${pool.id}/jobs`) return route.fulfill({ json: jobPage(url.searchParams) });
    if (path === `/pools/${pool.id}/job-filters`) return route.fulfill({ json: jobFilters() });
    if (path === `/pools/${pool.id}/stats`) return route.fulfill({ json: stats(url.searchParams.get("since")) });
    const json = answers.get(path);
    if (json !== undefined) return route.fulfill({ json });
    const notFound: ErrorResponse = { error: { code: "notFound", message: `Nothing at ${path}.` } };
    return route.fulfill({ status: 404, json: notFound });
}

/** Signs in, as a browser that kept its password, and answers the API from here on. */
export async function signIn(page: Page): Promise<void> {
    await page.addInitScript(() => localStorage.setItem("taiverns.key", "my-password"));
    for (const pattern of ["**/me", "**/pools", "**/pools/**"]) await page.route(pattern, answer);
}

/** Signs in and opens the page of the quest whose loot is a picture, or of another, at a fixed time, so that how long ago it was posted stays the same. */
export async function openQuest(page: Page, quest = job): Promise<void> {
    await page.clock.setFixedTime(new Date(now));
    await signIn(page);
    await page.goto(`/#/pools/${pool.id}/jobs/${quest.id}`);
}

/** Signs in and opens the page of the quest whose loot is sounds. */
export const openSoundQuest = (page: Page): Promise<void> => openQuest(page, soundJob);

/** Signs in and opens the page of the quest whose loot is a film. */
export const openFilmQuest = (page: Page): Promise<void> => openQuest(page, filmJob);

/**
 * Signs in and opens the tAIvern's Peons tab, at a fixed time, so that how long ago each peon was heard from stays the
 * same. The board shows the peons at their first turn until `takeTurns` moves them on to the next. The offline peon is
 * the user's own, by its machine's name, unless `offline` says otherwise. Removed from the tAIvern or its key revoked, it
 * leaves the tAIvern's keys as on the server, while the board still knows it; `runsTo` keeps where each revocation sent
 * its runs, for the test to check.
 */
export async function openPeons(page: Page, offline: Partial<Pick<Key, "accountId" | "name">> = {}): Promise<{ takeTurns: () => void; offlineKey: () => Key; runsTo: (string | null)[] }> {
    let turn = 0;
    let offlineKey: Key = { ...offlineMachine.key, ...offline };
    const runsTo: (string | null)[] = [];
    const shown = () => {
        const view = board(turn);
        return { ...view, workers: view.workers.map((worker) => (worker.id === offlineKey.id ? { ...worker, accountId: offlineKey.accountId } : worker)) };
    };
    const changeKey = (route: Route, change: Partial<Key>) => {
        offlineKey = { ...offlineKey, ...change };
        return route.fulfill({ json: offlineKey });
    };
    await page.clock.setFixedTime(new Date(now));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: shown() }));
    await page.route(`**/pools/${pool.id}/keys`, (route) => route.fulfill({ json: [...machines.map((each) => each.key), offlineKey, questGiver] }));
    await page.route(`**/pools/${pool.id}/keys/${offlineKey.id}`, (route) => changeKey(route, { pools: [] }));
    await page.route(`**/accounts/${offlineKey.accountId}/keys/${offlineKey.id}*`, (route) => {
        runsTo.push(new URL(route.request().url()).searchParams.get("runsTo"));
        return changeKey(route, { revokedAt: new Date(now).toISOString() });
    });
    await page.goto(`/#/pools/${pool.id}/workers`);
    return { takeTurns: () => (turn += 1), offlineKey: () => offlineKey, runsTo };
}

/** Signs in and opens the tAIvern's board, at a fixed time, so that how long ago the quest ended stays the same. */
export async function openBoard(page: Page): Promise<void> {
    await page.clock.setFixedTime(new Date(now));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: board(0) }));
    await page.goto(`/#/pools/${pool.id}`);
}

/** Signs in and opens the tAIvern's History tab, at a fixed time, so that how long ago each quest ended stays the same. */
export async function openHistory(page: Page): Promise<void> {
    await page.clock.setFixedTime(new Date(now));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: board(0) }));
    await page.goto(`/#/pools/${pool.id}/jobs`);
}

/** Signs in and opens the tAIvern's Stats tab, on the finished quest's day. */
export async function openStats(page: Page): Promise<void> {
    await page.clock.setFixedTime(new Date(now));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: board(0) }));
    await page.goto(`/#/pools/${pool.id}/stats`);
}

/** The code a machine waiting to be paired shows. */
export const pairingCode = "BCDF-GHJK";

/**
 * Signs in and opens the page that approves a peon's pairing, at a fixed time, where a machine named `machine` waits
 * with `pairingCode`, and the user's keys are their peons' and quest giver's. Answers each approval as the server does,
 * and keeps what was asked, for the test to check.
 */
export async function openPairing(page: Page, machine: string): Promise<{ approvals: ApprovePairingRequest[] }> {
    const approvals: ApprovePairingRequest[] = [];
    const waiting: Pairing = { machine, from: "192.0.2.1 · Warsaw, PL", createdAt: new Date(now).toISOString(), expiresAt: new Date(now + 15 * 60_000).toISOString(), pools: null, replaces: null };
    await page.clock.setFixedTime(new Date(now));
    await signIn(page);
    await page.route(`**/accounts/${me.account.id}/keys`, (route) => route.fulfill({ json: [accountKey, ...machines.map((each) => each.key), offlineMachine.key, questGiver] }));
    await page.route("**/pairings/find", (route) => route.fulfill({ json: waiting }));
    await page.route("**/pairings/approve", (route) => {
        const approval = route.request().postDataJSON() as ApprovePairingRequest;
        approvals.push(approval);
        return route.fulfill({ json: { ...waiting, pools: approval.pools ?? [], replaces: approval.replaces ?? null } });
    });
    await page.goto("/#/pair");
    return { approvals };
}

/** A peon's page open on the dashboard, and what the test changes about it. */
export interface OpenPeon {
    /** The peon's state on the board from here on. */
    change(status: Partial<WorkerStatus>): void;
    /** How many times the dashboard asked the peon for something. */
    asked(): number;
}

/**
 * Signs in and opens the tAIvern's Peons tab, where the user's peon `peon` answers for its page with `answer`, at the time
 * `at`, unless its state on the board, `status`, says otherwise.
 */
export async function openPeonToControl(page: Page, at: string, answer: (request: PageRequest) => PageAnswer, status: Partial<WorkerStatus> = {}): Promise<OpenPeon> {
    let shown = { ...workerStatus({ key: peon, vramGb: [24] }, "busy"), ...status };
    let asked = 0;
    await page.clock.setFixedTime(new Date(at));
    await signIn(page);
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: { ...board(0), workers: [shown] } }));
    await page.route(`**/pools/${pool.id}/workers/${peon.id}/page`, (route) => {
        asked += 1;
        return route.fulfill({ json: answer(route.request().postDataJSON() as PageRequest) });
    });
    await page.goto(`/#/pools/${pool.id}/workers`);
    return { change: (status) => (shown = { ...shown, ...status }), asked: () => asked };
}

/** The address of the peon's page on the dashboard. */
export const peonPageAddress = `/#/pools/${pool.id}/workers/${peon.id}`;
