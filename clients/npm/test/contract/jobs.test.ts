// The client's jobs and files against the real server: a job goes to a peon and its loot comes back.

import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import type { Progress } from "@taiverns/shared";
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { JobFailedError, TaivernsError } from "../../src/api";
import { openStates, TaivernsClient } from "../../src/client";
import { closeClients, newClient, type Peon, newPool, serverUrl, testKind, testPlugin } from "./harness";

let folder: string;
const peons: Peon[] = [];

beforeAll(async () => {
    folder = await mkdtemp(join(tmpdir(), "taiverns-npm-jobs-"));
});

afterAll(async () => {
    await rm(folder, { recursive: true, force: true });
});

afterEach(() => {
    for (const peon of peons.splice(0)) peon.stop();
    closeClients();
});

const started = (peon: Peon) => (peons.push(peon), peon);

describe("a job", () => {
    it("goes to a peon with its file, reports its progress in order, and its loot comes back", async () => {
        const { user, pool, client } = await newPool("one job");
        started(await user.startPeon(pool));
        const bytes = new TextEncoder().encode("an input picture, in bytes");
        const picture = join(folder, "picture.webp");
        await writeFile(picture, bytes);
        const input = { text: "turn it into a watercolour", steps: 4, stepMs: 200, seed: 42 };

        const job = await client.post(testKind, input, { files: [picture] });
        const progress: Progress[] = [];
        for await (const reported of job.progress()) progress.push(reported);
        const result = await job.result<{ input: typeof input; files: string[] }>();
        const output = join(folder, "out", "loot.webp");
        await client.download(result.files[0]!, output);

        expect(job.job.state).toBe("succeeded");
        expect(result.output.input).toEqual(input);
        expect(progress.length).toBeGreaterThan(0);
        expect(progress.every((reported) => reported.steps === input.steps && reported.todo === 1 && reported.todos === 1)).toBe(true);
        const steps = progress.map((reported) => reported.step ?? 0);
        expect(steps).toEqual([...steps].sort((a, b) => a - b));
        expect(new Uint8Array(await readFile(output))).toEqual(bytes);
        expect(await client.readFile(result.files[0]!)).toEqual(bytes);
        expect(result.seed).toBe(input.seed);
        expect(job.job.attempts.map((attempt) => [attempt.outcome, attempt.record?.plugin])).toEqual([["succeeded", testPlugin.name]]);
        // With no store, the file and the loot went directly between client and peon, both on this machine.
        expect(job.job.attempts[0]!.record?.transfer).toEqual({ inputs: "local", outputs: "local" });
        const elsewhere = await user.newClient(pool);
        expect(await elsewhere.readFile(result.files[0]!).catch((error: unknown) => (error as TaivernsError).status)).toBe(404);
    });

    it("of several todos goes to one peon, which runs them all and reports each one's loot, or why it failed, in their order", async () => {
        const { user, pool, client } = await newPool("several todos");
        const peon = started(await user.startPeon(pool));
        const pictures = ["a first picture", "a third picture"].map((text) => new TextEncoder().encode(text));
        const raised = { code: "emptyPrompt", message: "the prompt is empty", retryable: false };

        const job = await client.postTodos(testKind, [{ input: { text: "first", steps: 1 }, files: [pictures[0]!] }, { input: { steps: 1, fail: raised } }, { input: { text: "third", steps: 1 }, files: [pictures[1]!] }]);
        const progress: Progress[] = [];
        for await (const reported of job.progress()) progress.push(reported);
        const results = await job.results<{ input: { text: string } }>();

        expect([job.job.state, peon.started, job.job.attempts.length]).toEqual(["succeeded", [job.id], 1]);
        expect(results.map((todo) => (todo.error === null ? todo.output.input.text : todo.error))).toEqual(["first", raised, "third"]);
        expect([await client.readFile(results[0]!.files[0]!), await client.readFile(results[2]!.files[0]!)]).toEqual(pictures);
        expect(new Set(progress.map((reported) => `${reported.todo} of ${reported.todos}`))).toEqual(new Set(["1 of 3", "2 of 3", "3 of 3"]));
        await expect(job.result()).rejects.toThrow("results()");
    });

    it("with no direct path goes through the pool's store, file and loot", async () => {
        const { user, pool, client } = await newPool("no direct path", { store: true });
        started(await user.startPeon(pool, { direct: false }));
        const bytes = new TextEncoder().encode("an input picture that goes the long way round");

        const job = await client.post(testKind, { text: "through the store" }, { files: [bytes] });
        const result = await job.result();

        expect(await client.readFile(result.files[0]!)).toEqual(bytes);
        expect(job.job.attempts.map((attempt) => attempt.record?.transfer)).toEqual([{ inputs: "store", outputs: "store" }]);
    });

    it("of several todos uploaded beforehand needs nothing of its quest giver, which collects the loot from the store later", async () => {
        const { user, pool, client } = await newPool("uploaded todos", { store: true });
        const pictures = ["a first picture left in the store", "a second picture left in the store"].map((text) => new TextEncoder().encode(text));
        const files = await Promise.all(pictures.map((bytes) => client.upload(bytes)));

        const posted = await client.postUploadedTodos(testKind, [{ input: { text: "first" }, files: [files[0]!] }, { input: { text: "second" }, files: [files[1]!] }]);
        client.close();
        started(await user.startPeon(pool));
        const later = await user.newClient(pool);
        const job = await later.find(posted.id);
        const results = await job.results<{ input: { text: string } }>();

        expect(results.map((todo) => (todo.error === null ? todo.output.input.text : todo.error))).toEqual(["first", "second"]);
        expect(await Promise.all(results.map((todo) => later.readFile(todo.files[0]!)))).toEqual(pictures);
        expect(job.job.attempts.map((attempt) => attempt.record?.transfer)).toEqual([{ inputs: "store", outputs: "store" }]);
    });

    it("posted to a pool with a store needs nothing of its quest giver once its files are copied there, and its loot waits in the store", async () => {
        const { user, pool, client } = await newPool("copied to the store", { store: true });
        const bytes = new TextEncoder().encode("an input picture copied to the store as its job is posted");

        const posted = await client.post(testKind, { text: "left behind" }, { files: [bytes] });
        const inputs = posted.job.todos.flatMap((todo) => [todo.input!.sha256, ...todo.files]);
        await vi.waitFor(() => Promise.all(inputs.map((sha256) => client.readFile(sha256))), { timeout: 30_000, interval: 200 });
        client.close();
        started(await user.startPeon(pool));
        const later = await user.newClient(pool);
        const job = await later.find(posted.id);
        const result = await job.result();

        expect(await later.readFile(result.files[0]!)).toEqual(bytes);
        expect(job.job.attempts.map((attempt) => attempt.record?.transfer)).toEqual([{ inputs: "store", outputs: "store" }]);
    });

    it.each(["onedrive", "googleDrive"] as const)("with no direct path goes through a store in %s, its owner signed in there, file and loot", async (kind) => {
        const { user, pool, client } = await newPool(`a store in ${kind}`);
        const landed = await user.connectAccountStore(pool, kind);
        expect([landed.search, landed.hash]).toEqual(["?store=connected", `#/pools/${pool}/storage`]);
        started(await user.startPeon(pool, { direct: false }));
        // Bigger than a request takes, so that OneDrive's go in parts.
        const bytes = Uint8Array.from({ length: 7 * 1024 * 1024 }, (_, index) => (index * 13) % 251);

        const job = await client.post(testKind, { text: `through ${kind}` }, { files: [bytes] });
        const result = await job.result();

        expect(await client.readFile(result.files[0]!)).toEqual(bytes);
        expect(job.job.attempts.map((attempt) => attempt.record?.transfer)).toEqual([{ inputs: "store", outputs: "store" }]);
    });

    it("with no direct path and no store fails, to be tried again", async () => {
        const { user, pool, client } = await newPool("nowhere to go");
        started(await user.startPeon(pool, { direct: false }));

        const job = await client.post(testKind, { text: "stuck" }, { files: [new TextEncoder().encode("an input picture with no way to go")], maxAttempts: 1 });
        const failure = await job.result().catch((error: unknown) => error);

        expect(failure).toBeInstanceOf(JobFailedError);
        expect(job.job.attempts.map((attempt) => [attempt.error?.code, attempt.error?.retryable])).toEqual([["noDirectPath", true]]);
    });

    it("that fails in its plugin throws the error the plugin raised", async () => {
        const { user, pool, client } = await newPool("a failure");
        started(await user.startPeon(pool));
        const raised = { code: "emptyPrompt", message: "the prompt is empty", retryable: false };

        const job = await client.post(testKind, { steps: 1, fail: raised });
        const failure = await job.result().catch((error: unknown) => error);

        expect(failure).toBeInstanceOf(JobFailedError);
        expect((failure as JobFailedError).job.state).toBe("failed");
        expect((failure as JobFailedError).job.error).toEqual(raised);
    });

    it("cancelled by its quest giver ends cancelled, and the peon takes the next", async () => {
        const { user, pool, client } = await newPool("a cancel");
        const peon = started(await user.startPeon(pool));

        const job = await client.post(testKind, { steps: 100, stepMs: 200 });
        for await (const _ of job.progress()) break;
        await job.cancel();
        const text = "next";
        const next = await client.post(testKind, { text });
        const result = await next.result<{ input: { text: string } }>();
        const failure = await job.result().catch((error: unknown) => error);

        expect((failure as JobFailedError).job.state).toBe("cancelled");
        expect(result.output.input.text).toBe(text);
        expect(peon.started).toEqual([job.id, next.id]);
    });

    it("is found again by its id, and posted once under one idempotency key", async () => {
        const { client } = await newPool("found again");
        const options = { idempotencyKey: "my-request-1", priority: { class: "interactive" as const, value: 5 }, maxAttempts: 2 };

        const posted = await client.post(testKind, { text: "once" }, options);
        const again = await client.post(testKind, { text: "once" }, options);
        const found = await client.find(posted.id);

        expect(again.id).toBe(posted.id);
        expect(found.job).toMatchObject({ id: posted.id, state: "queued", priority: options.priority, maxAttempts: options.maxAttempts, idempotencyKey: options.idempotencyKey });
    });

    it("is found by the tags it was posted with, among its quest giver's others", async () => {
        const { client } = await newPool("tagged");
        const first = await client.post(testKind, { text: "first" }, { tags: ["my project", "first task"] });
        const second = await client.post(testKind, { text: "second" }, { tags: ["my project", "second task"] });
        await client.post(testKind, { text: "other" }, { tags: ["another project"] });
        await client.post(testKind, { text: "untagged" });

        expect((await all(client.list({ tags: ["my project"] }))).map((job) => [job.id, job.tags])).toEqual([second, first].map((job) => [job.id, job.job.tags]));
        expect((await all(client.list({ tags: ["my project", "first task"] }))).map((job) => job.id)).toEqual([first.id]);
        expect(first.job.tags).toEqual(["my project", "first task"]);
        for (const job of await all(client.list({ states: openStates }))) await client.cancel(job.id);
    });

    it("left by a quest giver that started again is found among its open ones, and cancelled", async () => {
        const { user, pool } = await newPool("started again");
        const key = await user.newKey("client", "a quest giver", pool);
        const before = await newClient(pool, key);
        const cancelled = await before.post(testKind, { text: "cancelled" });
        await cancelled.cancel();
        const left = [await before.post(testKind, { text: "first" }), await before.post(testKind, { text: "second" })].map((job) => job.id).reverse();
        before.close();

        const again = await newClient(pool, key);
        const open = await all(again.list({ states: openStates }));
        for (const job of open) await again.cancel(job.id);

        expect(open.map((job) => [job.id, job.state])).toEqual(left.map((id) => [id, "queued"]));
        expect(await all(again.list({ states: openStates }))).toEqual([]);
        expect((await all(again.list())).map((job) => [job.id, job.state])).toEqual([...left, cancelled.id].map((id) => [id, "cancelled"]));
    });

    it("waits with the reason the server gives while no peon can run it", async () => {
        const { client } = await newPool("nobody home");

        const job = await client.post(testKind);

        expect((await job.refresh()).waiting?.reason).toBe("noWorkers");
    });
});

describe("keys", () => {
    it("can't reach another pool's jobs or files, and the server says so", async () => {
        const { client } = await newPool("kept to itself", { store: true });
        const { user: stranger, pool: strangersPool, client: strangersClient } = await newPool("the stranger's");
        const sha256 = await client.upload(new TextEncoder().encode("a private picture"));
        const job = await client.postUploaded(testKind, { text: "private" }, [sha256]);
        const reaching = new TaivernsClient(serverUrl, client.pool, await stranger.newKey("client", "a reaching quest giver", strangersPool));

        const refusals = await Promise.all([reaching.get(job.id), reaching.events(job.id).next(), reaching.readFile(sha256), strangersClient.readFile(sha256)].map((call) => call.catch((error: unknown) => error)));

        for (const refused of refusals) expect(refused).toBeInstanceOf(TaivernsError);
        expect(refusals.map((refused) => (refused as TaivernsError).status)).toEqual([404, 404, 404, 404]);
        expect((await job.refresh()).state).toBe("queued");
    });

    it("of a peon posts no jobs", async () => {
        const { user, pool } = await newPool("a peon's key");
        const peonsKey = new TaivernsClient(serverUrl, pool, await user.newKey("worker", "a peon that may not post", pool));

        const refused = await peonsKey.post(testKind).catch((error: unknown) => error);

        expect(refused).toBeInstanceOf(TaivernsError);
        expect((refused as TaivernsError).status).toBe(403);
    });
});

async function all<T>(items: AsyncIterable<T>): Promise<T[]> {
    const taken: T[] = [];
    for await (const item of items) taken.push(item);
    return taken;
}
