// The client's jobs and files against the real server: a job goes to a peon and its loot comes back.

import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import type { Progress } from "@taiverns/shared";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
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
        expect(progress.every((reported) => reported.steps === input.steps)).toBe(true);
        const steps = progress.map((reported) => reported.step ?? 0);
        expect(steps).toEqual([...steps].sort((a, b) => a - b));
        expect(new Uint8Array(await readFile(output))).toEqual(bytes);
        expect(await client.readFile(result.files[0]!)).toEqual(bytes);
        expect(job.job.attempts.map((attempt) => [attempt.outcome, attempt.record?.plugin, attempt.record?.seed])).toEqual([["succeeded", testPlugin.name, input.seed]]);
        // With no store, the file and the loot went directly between client and peon, both on this machine.
        expect(job.job.attempts[0]!.record?.transfer).toEqual({ inputs: "local", outputs: "local" });
        const elsewhere = await user.newClient(pool);
        expect(await elsewhere.readFile(result.files[0]!).catch((error: unknown) => (error as TaivernsError).status)).toBe(404);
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

        const job = await client.post(testKind, { text: "waiting" });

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
        const peonsKey = new TaivernsClient(serverUrl, pool, await user.newKey("worker", "a peon that may not post"));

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
