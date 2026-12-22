// A worker's page on the dashboard (CONTEXT.md, decision 84): what it asks goes to the worker over its connection, a job in
// hand or not, and the answer comes back to its own user alone.

import type { PageAnswer, PageRequest, ServerMessage } from "@taiverns/shared";
import { afterEach, describe, expect, it } from "vitest";
import type { Principal } from "../src/auth";
import type { WorkerRow } from "../src/board-store";
import { pageAnswerMs, WorkerPages } from "../src/worker-pages";
import { addMember, adminKey, call, expectJson, newKey, newUser, postJob, TestWorker, type User } from "./helpers";

const stateRequest: PageRequest = { method: "GET", path: "updates?after=5" };
const answered: PageAnswer = { status: 409, contentType: "text/plain; charset=utf-8", body: btoa("It can't be done now.") };

const workers: TestWorker[] = [];

afterEach(() => {
    for (const worker of workers.splice(0)) worker.close();
});

async function start(user: User, options: Parameters<typeof TestWorker.start>[2] = { servesPage: true }): Promise<TestWorker> {
    const worker = await TestWorker.start(user.pool.id, user.worker.secret, options);
    workers.push(worker);
    return worker;
}

const page = (user: User) => `/pools/${user.pool.id}/workers/${user.worker.id}/page`;

/** The code of the refusal the call gets. */
async function refusal(status: number, path: string, key: string, body: unknown): Promise<string> {
    return (await expectJson<{ error: { code: string } }>(status, "POST", path, key, body)).error.code;
}

describe("a worker's page", () => {
    it("is answered by the worker, with a job in hand or none, and its user gets the answer as it is", async () => {
        const user = await newUser();
        const worker = await start(user);
        for (const job of [false, true]) {
            if (job) {
                await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
                expect(await worker.ready()).not.toBeNull();
            }
            const asking = expectJson<PageAnswer>(200, "POST", page(user), user.key.secret, { ...stateRequest, body: { on: job } });
            const asked = await worker.expect("pageRequest");
            expect(asked).toMatchObject({ ...stateRequest, body: { on: job } });
            await expectJson(200, "POST", `${page(user)}/${asked.id}`, user.worker.secret, answered);
            expect(await asking).toEqual(answered);
            // Answered once: nobody waits for it any more.
            expect(await refusal(404, `${page(user)}/${asked.id}`, user.worker.secret, answered)).toBe("notFound");
        }
    });

    it("opens to the worker's own user alone: not to the pool's owner, nor to an admin, nor to its own keys for work", async () => {
        const [owner, other] = [await newUser(), await newUser()];
        await addMember(owner, owner.pool.id, other);
        const theirs = await newKey(other.account.id, "worker", "their peon", owner.pool.id);
        const worker = await TestWorker.start(owner.pool.id, theirs.secret, { servesPage: true });
        workers.push(worker);
        const path = `/pools/${owner.pool.id}/workers/${theirs.id}/page`;

        for (const key of [owner.key.secret, adminKey, owner.client.secret, theirs.secret]) expect(await refusal(403, path, key, stateRequest)).toBe("forbidden");
        expect(worker.unread).toEqual([]);

        const asking = expectJson<PageAnswer>(200, "POST", path, other.key.secret, stateRequest);
        const { id } = await worker.expect("pageRequest");
        // Another worker of the pool doesn't answer in its place.
        expect(await refusal(403, `${path}/${id}`, owner.worker.secret, answered)).toBe("forbidden");
        expect(await refusal(404, `${page(owner)}/${id}`, owner.worker.secret, answered)).toBe("notFound");
        await expectJson(200, "POST", `${path}/${id}`, theirs.secret, answered);
        expect(await asking).toEqual(answered);
    });

    it("isn't there while the worker is offline, and nothing is kept for when it is back", async () => {
        const user = await newUser();
        expect(await refusal(404, page(user), user.key.secret, stateRequest)).toBe("notFound");
        const worker = await start(user);
        worker.close();
        await expect.poll(() => refusal(503, page(user), user.key.secret, stateRequest)).toBe("workerAway");

        const back = await start(user);
        expect(await back.ready()).toBeNull();
        expect(back.unread).toEqual([]);
    });

    it("ends what a worker was asked when it goes offline before it answers", async () => {
        const user = await newUser();
        const worker = await start(user);
        const asking = refusal(503, page(user), user.key.secret, stateRequest);
        await worker.expect("pageRequest");
        worker.close();
        expect(await asking).toBe("workerAway");
    });

    it("needs a worker that says it answers: one built before isn't asked, and the board says so", async () => {
        const user = await newUser();
        const worker = await start(user, {});
        expect(await refusal(409, page(user), user.key.secret, stateRequest)).toBe("conflict");
        expect(worker.unread).toEqual([]);
        const servesPage = async () => (await expectJson<{ workers: { servesPage: boolean }[] }>(200, "GET", `/pools/${user.pool.id}/board`, user.key.secret)).workers.map((each) => each.servesPage);
        expect(await servesPage()).toEqual([false]);

        await worker.register({ servesPage: true });
        expect(await servesPage()).toEqual([true]);
    });

    it("refuses a request or an answer that isn't one", async () => {
        const user = await newUser();
        await start(user);
        for (const body of [{ method: "PUT", path: "state" }, { method: "GET" }, { method: "GET", path: "x".repeat(5000) }]) expect(await refusal(400, page(user), user.key.secret, body)).toBe("invalid");
        for (const body of [{ ...answered, status: 99 }, { status: 200, contentType: null }]) expect(await refusal(400, `${page(user)}/some-request`, user.worker.secret, body)).toBe("invalid");
        expect((await call("GET", page(user), user.key.secret)).status).toBe(404);
    });
});

describe("a request a worker doesn't answer", () => {
    it("ends once its time is up", async () => {
        const worker = { id: "worker-1", accountId: "user-1", plugins: [], servesPage: true } as unknown as WorkerRow;
        const sent: ServerMessage[] = [];
        const timers: { ms: number; done: () => void }[] = [];
        const pages = new WorkerPages(
            { getWorker: async () => worker },
            { isWorkerConnected: () => true, sendToWorker: (_, message) => sent.push(message) > 0 },
            (ms, done) => {
                timers.push({ ms, done });
                return () => {};
            },
        );
        const principal: Principal = { role: "account", accountId: worker.accountId, keyId: "key-1", admin: false };

        const asking = pages.ask(principal, worker.id, stateRequest);
        await expect.poll(() => sent.length).toBe(1);
        expect(timers.map((timer) => timer.ms)).toEqual([pageAnswerMs]);
        timers[0]!.done();

        await expect(asking).rejects.toMatchObject({ code: "workerAway" });
    });
});
