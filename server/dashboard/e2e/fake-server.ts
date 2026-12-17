// The server's API, as one tAIvern with one finished quest whose loot is a picture: answered in the browser, so that the
// dashboard's production build is tested alone. Whatever else a page asks for is answered "not found".

import type { Page, Route } from "@playwright/test";
import type { ErrorResponse, Job, Key, Me, Member, Pool } from "@taiverns/shared";
import { createHash } from "node:crypto";
import { picture } from "./picture";

const created = "2026-12-01T12:00:00.000Z";
const ended = "2026-12-01T12:01:00.000Z";
const kept = "2099-01-01T00:00:00.000Z";
const pictureHash = createHash("sha256").update(picture).digest("hex");

const pool: Pool = { id: "pool-1", name: "My tAIvern", ownerAccountId: "account-1", public: false, createdAt: created };
const accountKey: Key = { id: "key-1", accountId: "account-1", role: "account", name: "my password", pool: null, pools: null, createdAt: created, revokedAt: null, signedInWith: null };
const peon: Key = { id: "key-2", accountId: "account-1", role: "worker", name: "my-peon", pool: null, pools: [pool.id], createdAt: created, revokedAt: null, signedInWith: null };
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

const answers = new Map<string, unknown>([
    ["/me", me],
    ["/pools", [pool]],
    [`/pools/${pool.id}`, pool],
    [`/pools/${pool.id}/members`, members],
    [`/pools/${pool.id}/keys`, [peon, questGiver]],
    [`/pools/${pool.id}/jobs/${job.id}`, job],
]);

async function answer(route: Route): Promise<void> {
    const path = new URL(route.request().url()).pathname;
    if (path === `/pools/${pool.id}/files/${pictureHash}`) return route.fulfill({ body: picture, contentType: "application/octet-stream" });
    const json = answers.get(path);
    if (json !== undefined) return route.fulfill({ json });
    const notFound: ErrorResponse = { error: { code: "notFound", message: `Nothing at ${path}.` } };
    return route.fulfill({ status: 404, json: notFound });
}

/** Signs in, as a browser that kept its password, and opens the quest's page. */
export async function openQuest(page: Page): Promise<void> {
    await page.addInitScript(() => localStorage.setItem("taiverns.key", "my-password"));
    for (const pattern of ["**/me", "**/pools", "**/pools/**"]) await page.route(pattern, answer);
    await page.goto(`/#/pools/${pool.id}/jobs/${job.id}`);
}
