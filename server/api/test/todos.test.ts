// A job's todos (CONTEXT.md, decision 55): one worker takes them all and reports a result for each, the board keeps
// only the hashes of their input and output documents, and a job's size has limits.

import type { ErrorResponse, JsonFile, Todo, TodoResult } from "@taiverns/shared";
import { maxJobFiles, maxJsonBytes, maxTodos, workerProtocol } from "@taiverns/shared";
import { runInDurableObject } from "cloudflare:test";
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { SqliteBoardStore } from "../src/sqlite-board-store";
import { callJson, connectStore, document, done, getJob, handedOver, JobWatcher, machine, newUser, postJob, progressOf, record, sha256Of, TestWorker, testPlugin, uploadTo, useManualClock, workerVersion } from "./helpers";

const failure = (message: string) => ({ code: "invalid", message, retryable: false });

describe("a job's todos", () => {
    it("go to one worker in one offer, which reports a result for each, with a timeout for each", async () => {
        const user = await newUser();
        const clock = await useManualClock(user.pool.id);
        const todos: Todo[] = [];
        for (const prompt of ["a fox", "a hare", "an owl"]) todos.push({ input: await document({ prompt }), files: [] });
        const timeoutSeconds = 60;
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos, timeoutSeconds });
        const client = await JobWatcher.open(user.pool.id, user.client.secret, posted.id, true);
        const first = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await first.ready())!;
        expect([offer.todos, offer.deadlineAt]).toEqual([todos, new Date(clock.time + timeoutSeconds * 1000 * todos.length).toISOString()]);

        const progress = progressOf({ stage: "run", todo: 2, todos: todos.length });
        await first.heartbeat({ id: offer.id, attempt: offer.attempt, progress });
        expect((await getJob(user.pool.id, user.client.secret, posted.id)).progress).toEqual(progress);

        const results: TodoResult[] = [];
        for (const todo of todos) results.push({ output: await document({ echoed: todo.input!.sha256 }), files: [await sha256Of(`a picture for ${todo.input!.sha256}`)], error: null });
        const finished = await done(user.pool.id, user.worker.secret, offer, results, handedOver);
        expect([finished.state, finished.result, finished.attempts.length]).toEqual(["succeeded", { todos: results }, 1]);
        first.close();
        client.close();
    });

    it("succeed as a job when one of them does, and fail as one, with the first todo's error, when none does", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const twoTodos: Todo[] = [{ input: null, files: [] }, { input: null, files: [] }];

        const some = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: twoTodos });
        const someOffer = (await worker.ready())!;
        const mixed: TodoResult[] = [{ output: null, files: [], error: failure("not this one") }, { output: null, files: [], error: null }];
        expect((await done(user.pool.id, user.worker.secret, someOffer, mixed)).state).toBe("succeeded");

        const none = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: twoTodos });
        const noneOffer = (await worker.ready())!;
        const failed: TodoResult[] = [{ output: null, files: [], error: failure("the first") }, { output: null, files: [], error: failure("the second") }];
        const ended = await done(user.pool.id, user.worker.secret, noneOffer, failed);
        expect([ended.state, ended.result, ended.error?.code, ended.error?.retryable, ended.attempts.map((attempt) => attempt.outcome)]).toEqual(["failed", { todos: failed }, failed[0]!.error!.code, false, ["failed"]]);
        expect(ended.error?.message).toContain(failed[0]!.error!.message);
        // The worker repeats its report until it hears it was taken.
        expect(await done(user.pool.id, user.worker.secret, noneOffer, failed)).toEqual(ended);

        const one = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const oneOffer = (await worker.ready())!;
        const alone = failure("the only one");
        expect((await done(user.pool.id, user.worker.secret, oneOffer, [{ output: null, files: [], error: alone }])).error).toEqual(alone);
        expect([some.id, none.id, one.id]).toEqual([someOffer.id, noneOffer.id, oneOffer.id]);
        worker.close();
    });

    it("refuse a result that doesn't have one for each todo, or a failed todo with loot", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: null, files: [] }, { input: null, files: [] }] });
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        const report = (todos: unknown[]) => callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/jobs/${posted.id}/done`, user.worker.secret, { attempt: offer.attempt, result: { todos }, record: { ...record, transfer: handedOver } });
        const succeeded = { output: null, files: [], error: null };
        const withLoot = { output: await document("loot"), files: [], error: failure("failed") };

        for (const todos of [[succeeded], [succeeded, succeeded, succeeded], [succeeded, withLoot]]) {
            const refused = await report(todos);
            expect([todos.length, refused.status, refused.body.error.code]).toEqual([todos.length, 400, "invalid"]);
        }
        expect((await getJob(user.pool.id, user.client.secret, posted.id)).state).toBe("leased");
        worker.close();
    });

    it("hand back output documents as they do output files: the store must hold them, unless they went to the client directly", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        const offer = (await worker.ready())!;
        const output = await document({ echoed: "hello" });

        const refused = await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/jobs/${posted.id}/done`, user.worker.secret, { attempt: offer.attempt, result: { todos: [{ output, files: [], error: null }] }, record });
        expect([refused.status, refused.body.error.code, refused.body.error.message.includes(output.sha256)]).toEqual([400, "missingFiles", true]);
        expect((await done(user.pool.id, user.worker.secret, offer, [{ output, files: [], error: null }], handedOver)).state).toBe("succeeded");
        worker.close();
    });

    it("wait for their client when only it has an input document, as they do for an input file", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        const worker = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await worker.ready()).toBeNull();
        const away = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: await document({ prompt: "only the client has it" }), files: [] }] });
        expect(away.waiting?.reason).toBe("clientAway");

        const client = await JobWatcher.open(user.pool.id, user.client.secret, away.id, true);
        expect((await worker.expect("offer")).job.id).toBe(away.id);
        client.close();
        worker.close();

        await connectStore(user);
        const bytes = new TextEncoder().encode(JSON.stringify({ prompt: "the store has it" }));
        const held: JsonFile = { sha256: await uploadTo(user, bytes), size: bytes.length };
        const stored = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos: [{ input: held, files: [] }] });
        expect(stored.waiting?.reason).toBe("noWorkers");
    });
});

describe("a job's size", () => {
    it(`may be up to ${maxTodos} todos and ${maxJobFiles} input files across them`, async () => {
        const user = await newUser();
        const files = await Promise.all(Array.from({ length: maxJobFiles / maxTodos }, (_, index) => sha256Of(`file ${index}`)));
        const todos = Array.from({ length: maxTodos }, () => ({ input: null, files }));
        const posted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", todos });
        expect(posted.todos.length).toBe(maxTodos);
    });

    it("is refused past its limits, with what to do about it", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const file = await sha256Of("a picture");
        const tooLarge = { sha256: await sha256Of("a big document"), size: maxJsonBytes + 1 };
        const refusals: [string, unknown][] = [
            ["too many todos", { kind: "test.echo", todos: Array.from({ length: maxTodos + 1 }, () => ({ input: null, files: [] })) }],
            ["too many files", { kind: "test.echo", todos: [{ input: null, files: Array.from({ length: maxJobFiles }, () => file) }, { input: null, files: [file] }] }],
            ["too big an input document", { kind: "test.echo", todos: [{ input: tooLarge, files: [] }] }],
            ["the input of a client from before todos", { kind: "test.echo", input: { prompt: "a fox" } }],
            ["the files of a client from before todos", { kind: "test.echo", files: [file] }],
        ];
        for (const [why, body] of refusals) {
            const refused = await callJson<ErrorResponse>("POST", jobs, user.client.secret, body);
            expect([why, refused.status, refused.body.error.code]).toEqual([why, 400, "invalid"]);
            expect(refused.body.error.message).toContain("todos");
        }
    });
});

describe("a peon from before todos", () => {
    it("is told to update, and offered no job", async () => {
        const user = await newUser();
        await useManualClock(user.pool.id);
        await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const old = await TestWorker.connect(user.pool.id, user.worker.secret);
        old.send({ type: "register", workerVersion, plugins: [testPlugin], machine, loadedFiles: [], filesOnDisk: [], cache: null });
        expect((await old.expect("error")).message).toContain(String(workerProtocol));
        old.send({ type: "ready" });
        expect((await old.next()).type).toBe("error");
        old.close();

        const current = await TestWorker.start(user.pool.id, user.worker.secret);
        expect(await current.ready()).not.toBeNull();
        current.close();
    });
});

describe("a board from before todos", () => {
    it("moves its jobs to todos, keeps no input or output, and cancels those still open", async () => {
        const [photo, loot] = [await sha256Of("an input picture"), await sha256Of("an output picture")];
        const pool = env.POOLS.get(env.POOLS.idFromName("a pool from before todos"));
        const { jobs, attempts } = await runInDurableObject(pool, async (_, state) => {
            const sql = state.storage.sql;
            // A board from before todos kept no tallies.
            for (const { name } of sql.exec<{ name: string }>("select name from sqlite_master where type = 'trigger'").toArray()) sql.exec(`drop trigger ${name}`);
            for (const table of ["job_counts", "worker_tallies", "job_filter_values", "attempt_tallies"]) sql.exec(`drop table ${table}`);
            sql.exec("drop table jobs");
            sql.exec(`create table jobs (seq integer primary key autoincrement, id text not null unique, pool_id text not null, account_id text not null, key_id text not null, kind text not null, input text not null, files text not null,
                model text, model_version text, requirements text not null, priority text not null, timeout_seconds integer, max_attempts integer not null, idempotency_key text, client_away_seconds integer, client_away_ends_at integer, state text not null,
                attempts integer not null, worker_id text, lease_expires_at integer, deadline_at integer, progress text, result text, error text, created_at integer not null, updated_at integer not null, ended_at integer)`);
            const insert = (id: string, jobState: string, result: unknown, workerId: string | null) => sql.exec("insert into jobs (id, pool_id, account_id, key_id, kind, input, files, requirements, priority, max_attempts, state, attempts, worker_id, result, created_at, updated_at) values (?, 'a pool', 'an account', 'a key', 'test.echo', ?, ?, '{}', ?, 3, ?, ?, ?, ?, 0, 0)", id, JSON.stringify({ prompt: "a secret prompt" }), JSON.stringify([photo]), JSON.stringify({ class: "batch", value: 0 }), jobState, workerId === null ? 0 : 1, workerId, result === null ? null : JSON.stringify(result));
            insert("succeeded", "succeeded", { output: { said: "a secret answer" }, files: [loot] }, null);
            insert("queued", "queued", null, null);
            insert("running", "running", null, "a peon");
            sql.exec("insert into attempts (job_id, number, worker_id, leased_at, outcome, record) values ('running', 1, 'a peon', 0, null, ?)", JSON.stringify({ ...record, seed: 42, parameters: { prompt: "a secret prompt" } }));

            const store = new SqliteBoardStore(sql);
            const kept = await Promise.all(["succeeded", "queued", "running"].map((id) => store.getJob(id)));
            return { jobs: kept, attempts: await store.listAttempts("running") };
        });

        const [succeeded, queued, running] = jobs;
        expect([succeeded?.state, succeeded?.todos, succeeded?.result]).toEqual(["succeeded", [{ input: null, files: [photo] }], { todos: [{ output: null, files: [loot], error: null }] }]);
        for (const job of [queued, running]) expect([job?.state, job?.workerId, job?.todos, job?.error?.retryable, job?.endedAt === null]).toEqual(["cancelled", null, [{ input: null, files: [photo] }], false, false]);
        expect([attempts[0]?.outcome, attempts[0]?.record]).toEqual(["cancelled", record]);
        expect(JSON.stringify([jobs, attempts])).not.toContain("secret");
    });
});
