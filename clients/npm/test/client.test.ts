import type { ClientEvent, ClientMessage, JobEvent, JobSummary, JsonFile, OutputDocument, PostJobRequest, Progress, TodoResult } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { JobFailedError, TaivernsError } from "../src/api";
import { openStates, TaivernsClient } from "../src/client";
import { parseClientEvent } from "../src/following";
import { fakeFetch, jobIn, json, ScriptedSockets, type Seen, summaryIn, webCryptoSha256 } from "./fakes";

const progressOf = (step: number): Progress => ({ stage: "run", step, steps: 3, message: null, preview: null, todo: 1, todos: 1 });

/** A todo's output document, its bytes and how the board names it. */
async function outputDocument(document: OutputDocument): Promise<{ bytes: Uint8Array<ArrayBuffer>; file: JsonFile }> {
    const bytes = new TextEncoder().encode(JSON.stringify(document));
    return { bytes, file: { sha256: await webCryptoSha256(bytes), size: bytes.length } };
}

/** A server that answers a file's GET from `files`, by sha256, and any other call with `job`. */
const serving = (job: ReturnType<typeof jobIn>, files: Map<string, Uint8Array<ArrayBuffer>>) => (request: Seen | Request) => {
    const sha256 = new URL(request.url).pathname.match(/\/files\/([0-9a-f]{64})$/)?.[1];
    if (sha256 === undefined) return json(job);
    const bytes = files.get(sha256);
    return bytes === undefined ? json({ error: { code: "notFound", message: "no such file" } }, 404) : new Response(bytes);
};
const progressEvent = (step: number, jobId = "job-1"): JobEvent => ({ type: "progress", jobId, attempt: 1, progress: progressOf(step) });
const following = (jobs: string[], serve = false): ClientMessage => ({ type: "follow", jobs, serve });

/** A client whose server answers GETs of the job with `job`, and whose WebSockets play `scripts`, staying open with `keepOpen`. */
function clientWith(scripts: (ClientEvent[] | null | "error only")[], job = jobIn("running"), handle = (_: Request) => json(job), keepOpen = false) {
    const sockets = new ScriptedSockets(scripts, keepOpen);
    const { fetch, seen } = fakeFetch((request) => handle(new Request(request.url, { method: request.method })));
    return { client: new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch, WebSocket: sockets.WebSocket }), sockets, seen };
}

async function all<T>(events: AsyncIterable<T>): Promise<T[]> {
    const taken: T[] = [];
    for await (const event of events) taken.push(event);
    return taken;
}

describe("events", () => {
    it("reads the job's events in order, until its end, over the pool's WebSocket with the key, having said it follows the job", async () => {
        const script: JobEvent[] = [{ type: "state", job: jobIn("running") }, progressEvent(1), progressEvent(2), { type: "end", job: jobIn("succeeded") }];
        const { client, sockets } = clientWith([script]);

        const events = await all(client.events("job-1"));

        expect(events).toEqual(script);
        expect(sockets.opened).toEqual([{ url: "ws://taiverns.test/pools/my-pool/events", headers: { Authorization: "Bearer my-key" } }]);
        expect(sockets.sent).toEqual([[following(["job-1"])]]);
    });

    it("follows the job again when the connection drops before its end", async () => {
        const first: JobEvent[] = [{ type: "state", job: jobIn("running") }, progressEvent(1)];
        const second: JobEvent[] = [{ type: "state", job: jobIn("running") }, progressEvent(2), { type: "end", job: jobIn("succeeded") }];
        const { client, sockets } = clientWith([first, second]);

        const events = await all(client.events("job-1"));

        expect(events).toEqual([...first, ...second]);
        expect(sockets.sent).toEqual([[following(["job-1"])], [following(["job-1"])]]);
    });

    it("ends with the job as the server holds it, when the job ended while the connection was down", async () => {
        const ended = jobIn("failed", { error: { code: "lost", message: "the worker went away", retryable: false } });
        const { client, sockets } = clientWith([[{ type: "state", job: jobIn("running") }], [{ type: "end", job: ended }]]);

        const events = await all(client.events("job-1"));

        expect(events).toEqual([{ type: "state", job: jobIn("running") }, { type: "end", job: ended }]);
        expect(sockets.opened).toHaveLength(2);
    });

    it("follows all the jobs over one connection, giving each its own events, and closes it once it follows nothing", async () => {
        const [one, two] = [jobIn("running", { id: "job-1" }), jobIn("queued", { id: "job-2" })];
        const script: ClientEvent[] = [{ type: "state", job: one }, { type: "state", job: two }, progressEvent(1, "job-1"), { type: "end", job: { ...two, state: "cancelled" } }, progressEvent(2, "job-1"), { type: "end", job: { ...one, state: "succeeded" } }];
        const { client, sockets } = clientWith([script], one, undefined, true);

        const [first, second] = await Promise.all([all(client.events("job-1")), all(client.events("job-2"))]);

        expect(first).toEqual([script[0], script[2], script[4], script[5]]);
        expect(second).toEqual([script[1], script[3]]);
        expect(sockets.sent).toEqual([[following(["job-1", "job-2"])]]);
        expect(sockets.closedByClient).toBe(1);
    });

    it("says it no longer follows a job its caller stopped following, and closes the connection once it follows nothing", async () => {
        const { client, sockets } = clientWith([[{ type: "state", job: jobIn("running", { id: "job-1" }) }, { type: "state", job: jobIn("running", { id: "job-2" }) }]], jobIn("running"), undefined, true);
        const stops = [new AbortController(), new AbortController()];
        const followed = ["job-1", "job-2"].map((jobId, index) => all(client.events(jobId, { signal: stops[index]!.signal })).catch(() => {}));
        await expect.poll(() => sockets.sent[0]?.length).toBe(1);

        stops[1]!.abort();
        await followed[1];
        expect(sockets.sent[0]).toEqual([following(["job-1", "job-2"]), { type: "unfollow", jobs: ["job-2"] }]);
        expect(sockets.closedByClient).toBe(0);
        stops[0]!.abort();
        await followed[0];
        await expect.poll(() => sockets.closedByClient).toBe(1);
    });

    it("says why the server refused to follow the job, when the job says it", async () => {
        const refused = { error: { code: "notFound", message: "There is no such job." } };
        const { client } = clientWith([[{ type: "error", jobId: "job-1", code: "notFound", message: "There is no job job-1." }]], jobIn("running"), () => json(refused, 404));

        await expect(all(client.events("job-1"))).rejects.toMatchObject({ status: 404, ...refused.error });
    });

    it.each([null, "error only" as const])("says why the server refused the connection, when the job says it (socket: %s)", async (script) => {
        const refused = { error: { code: "notFound", message: "There is no such job." } };
        const { client } = clientWith([script], jobIn("running"), () => json(refused, 404));

        await expect(all(client.events("job-1"))).rejects.toMatchObject({ status: 404, ...refused.error });
    });

    it("stops with the signal's reason when it aborts before the socket opens", async () => {
        const { client } = clientWith(["error only"]);
        const reason = new Error("stopped");
        const stopping = new AbortController();

        const following = all(client.events("job-1", { signal: stopping.signal }));
        stopping.abort(reason);

        await expect(following).rejects.toBe(reason);
    });

    it("reads only the server's kinds of event, each of a job but for a refusal of a message", () => {
        const events: ClientEvent[] = [progressEvent(1), { type: "end", job: jobIn("succeeded") }, { type: "signal", jobId: "job-1", attempt: 1, signal: { type: "offer" } }, { type: "error", jobId: null, code: "invalid", message: "A message must be JSON." }];

        for (const event of events) expect(parseClientEvent(JSON.stringify(event))).toEqual(event);
        for (const text of [JSON.stringify({ type: "offer" }), JSON.stringify({ type: "progress" }), JSON.stringify({ type: "state", job: null }), "not JSON"]) expect(parseClientEvent(text)).toBeNull();
    });
});

describe("a posted job", () => {
    it("reports the worker's progress, and keeps the job's latest state", async () => {
        const ended = jobIn("succeeded", { result: { todos: [{ output: null, files: [], error: null }] } });
        const { client } = clientWith([[{ type: "state", job: jobIn("queued") }, progressEvent(1), progressEvent(2), { type: "end", job: ended }]], jobIn("queued"));
        const job = await client.find("job-1");

        const progress = await all(job.progress());

        expect(progress).toEqual([progressOf(1), progressOf(2)]);
        expect(job.job).toEqual(ended);
    });

    it("gives its loot once it succeeded, its output document read as the kind's own type", async () => {
        const document = { output: { text: "a watercolour", width: 512 }, seed: 42, parameters: { steps: 30 } };
        const { bytes, file } = await outputDocument(document);
        const files = ["a".repeat(64)];
        const ended = jobIn("succeeded", { result: { todos: [{ output: file, files, error: null }] } });
        const { client } = clientWith([[{ type: "state", job: jobIn("running") }, { type: "end", job: ended }]], jobIn("running"), serving(ended, new Map([[file.sha256, bytes]])));
        const job = await client.find("job-1");

        const result = await job.result<typeof document.output>();

        expect(result).toEqual({ ...document, files, error: null });
        expect(result.output.width).toBe(document.output.width);
    });

    it("gives each todo's loot, or why it failed, in their order, and leaves a job of several todos to results()", async () => {
        const documents = [{ output: "the first", seed: 1, parameters: null }, { output: "the third", seed: 3, parameters: null }];
        const read = await Promise.all(documents.map(outputDocument));
        const error = { code: "invalid", message: "the second can't be done", retryable: false };
        const todos: TodoResult[] = [{ output: read[0]!.file, files: [], error: null }, { output: null, files: [], error }, { output: read[1]!.file, files: [], error: null }];
        const ended = jobIn("succeeded", { todos: todos.map(() => ({ input: null, files: [] })), result: { todos } });
        const { client } = clientWith([], ended, serving(ended, new Map(read.map(({ file, bytes }) => [file.sha256, bytes]))));
        const job = await client.find("job-1");

        expect(await job.results<string>()).toEqual([
            { ...documents[0], files: [], error: null },
            { output: null, seed: null, parameters: null, files: [], error },
            { ...documents[1], files: [], error: null },
        ]);
        await expect(job.result()).rejects.toThrow("results()");
    });

    it("gives the todos' errors when every one failed, and throws the job from result()", async () => {
        const error = { code: "invalid", message: "nothing to do", retryable: false };
        const failed = jobIn("failed", { error, result: { todos: [{ output: null, files: [], error }] } });
        const { client } = clientWith([], failed);
        const job = await client.find("job-1");

        expect((await job.results()).map((todo) => todo.error)).toEqual([error]);
        expect(await job.result().catch((thrown: unknown) => thrown)).toBeInstanceOf(JobFailedError);
    });

    it("throws the job when it failed or was cancelled, without following a job already ended", async () => {
        const failed = jobIn("failed", { error: { code: "emptyPrompt", message: "the prompt is empty", retryable: false } });
        const cancelled = jobIn("cancelled");
        const running = clientWith([[{ type: "end", job: failed }]]);
        const ended = clientWith([], cancelled);

        const failure = await (await running.client.find("job-1")).result().catch((error: unknown) => error);
        const cancellation = await (await ended.client.find("job-1")).result().catch((error: unknown) => error);

        expect(failure).toBeInstanceOf(JobFailedError);
        expect((failure as JobFailedError).job).toEqual(failed);
        expect((cancellation as JobFailedError).job).toEqual(cancelled);
        expect(ended.sockets.opened).toHaveLength(0);
    });

    it("says why the server cancelled a job, in a reason it reads as it is even when it doesn't know it", async () => {
        const reason = { code: "aReasonFromANewerServer", message: "the server ended it for a reason of its own", retryable: false };
        const { client } = clientWith([], jobIn("cancelled", { error: reason }));

        const cancellation = await (await client.find("job-1")).result().catch((error: unknown) => error);

        expect((cancellation as JobFailedError).job.error).toEqual(reason);
        expect((cancellation as JobFailedError).message).toContain(reason.message);
    });
});

describe("posting", () => {
    it("posts the kind, its input and the options given, leaving the rest to the server's defaults", async () => {
        const { fetch, seen } = fakeFetch(() => json(jobIn("queued"), 201));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch });
        const input = { prompt: "turn it into a watercolour", seed: 42 };

        const tags = ["my project", "my task"];

        await client.post("image.edit", input, { model: "my-image-model@2", maxAttempts: 1, tags, clientAwaySeconds: 600 });
        client.close();

        const document = new TextEncoder().encode(JSON.stringify(input));
        expect(seen[0]!.url.pathname).toBe("/pools/my-pool/jobs");
        expect(JSON.parse(new TextDecoder().decode(seen[0]!.body))).toEqual({ kind: "image.edit", todos: [{ input: { sha256: await webCryptoSha256(document), size: document.length }, files: [] }], model: "my-image-model@2", maxAttempts: 1, tags, clientAwaySeconds: 600 });
    });

    it("posts each todo's input as a JSON document by hash, once for todos that share one, and none for a todo with no input", async () => {
        const { fetch, seen } = fakeFetch(() => json(jobIn("queued"), 201));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch });
        const picture = new Uint8Array([1, 2, 3]);
        const shared = { prompt: "a fox" };

        await client.postTodos("image.generate", [{ input: shared }, { input: shared, files: [picture] }, {}]);
        client.close();

        const posted = JSON.parse(new TextDecoder().decode(seen[0]!.body)) as PostJobRequest;
        const document = new TextEncoder().encode(JSON.stringify(shared));
        const input = { sha256: await webCryptoSha256(document), size: document.length };
        expect(posted.todos).toEqual([{ input, files: [] }, { input, files: [await webCryptoSha256(picture)] }, { input: null, files: [] }]);
    });

    it("serves the jobs it posts over its one connection, and closes it once it serves and follows nothing", async () => {
        const sockets = new ScriptedSockets([[]], true);
        let posted = 0;
        // A pool with no store, which refuses the copies of the jobs' files.
        const { fetch } = fakeFetch((request) => (request.url.pathname.endsWith("/jobs") ? json(jobIn("queued", { id: `job-${++posted}` }), 201) : json({ error: { code: "noStore", message: "The pool has no store." } }, 409)));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch, WebSocket: sockets.WebSocket });

        await client.post("image.edit", { prompt: "a watercolour" }, { files: [new Uint8Array([1, 2, 3])] });
        await client.post("image.edit", { prompt: "an oil painting" });
        // Said in one message or two, as the jobs came before the connection opened or after.
        const served = () => (sockets.sent[0] ?? []).flatMap((message) => ((message as ClientMessage).type === "follow" && (message as { serve: boolean }).serve ? (message as { jobs: string[] }).jobs : []));
        await expect.poll(served).toEqual(["job-1", "job-2"]);
        client.close();

        expect(sockets.opened).toHaveLength(1);
        await expect.poll(() => sockets.closedByClient).toBe(1);
    });

    it("copies the job's input document and files to the pool's store once it is posted", async () => {
        const sockets = new ScriptedSockets([[]], true);
        const { fetch, seen } = fakeFetch((request) => (request.url.pathname.endsWith("/files") ? json({ sha256: "held", exists: true, upload: null }) : json(jobIn("queued"), 201)));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch, WebSocket: sockets.WebSocket });
        const input = { prompt: "a watercolour" };
        const picture = new Uint8Array([1, 2, 3]);

        await client.post("image.edit", input, { files: [picture] });
        const asked = () => seen.filter((request) => request.url.pathname === "/pools/my-pool/files").map((request) => (JSON.parse(new TextDecoder().decode(request.body)) as { sha256: string }).sha256);
        await expect.poll(asked).toHaveLength(2);
        client.close();

        expect(asked().toSorted()).toEqual([await webCryptoSha256(new TextEncoder().encode(JSON.stringify(input))), await webCryptoSha256(picture)].toSorted());
        expect(seen[0]!.url.pathname).toBe("/pools/my-pool/jobs");
    });

    it("uploads a file that two jobs name once, while its upload is on its way", async () => {
        const sockets = new ScriptedSockets([[]], true);
        let release = () => {};
        const held = new Promise<void>((resolve) => (release = resolve));
        let posted = 0;
        const plan = { sha256: "irrelevant", exists: false, upload: { parts: [{ method: "PUT", url: "http://bucket.test/part/1", headers: {}, offset: 0, length: 3 }], complete: null, expiresAt: "2026-12-08T00:00:00.000Z" } };
        const { fetch, seen } = fakeFetch(async (request) => {
            if (request.url.host === "bucket.test") return (await held, new Response(null, { status: 200 }));
            if (request.url.pathname.endsWith("/files")) return json(plan);
            return json(jobIn("queued", { id: `job-${++posted}` }), 201);
        });
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch, WebSocket: sockets.WebSocket });
        const picture = new Uint8Array([1, 2, 3]);
        const sent = () => seen.filter((request) => request.url.host === "bucket.test").length;

        await client.postTodos("image.edit", [{ files: [picture] }]);
        await expect.poll(sent).toBe(1);
        await client.postTodos("image.edit", [{ files: [picture] }]);
        await new Promise((resolve) => setTimeout(resolve, 50));
        release();
        await new Promise((resolve) => setTimeout(resolve, 50));
        client.close();

        expect(sent()).toBe(1);
        expect(seen.filter((request) => request.url.pathname.endsWith("/files"))).toHaveLength(1);
    });

    it("throws the server's refusal", async () => {
        const refused = { error: { code: "forbidden", message: "A worker key posts no jobs." } };
        const { fetch } = fakeFetch(() => json(refused, 403));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch });

        const failure = await client.post("image.edit").catch((error: unknown) => error);

        expect(failure).toBeInstanceOf(TaivernsError);
        expect(failure).toMatchObject({ status: 403, ...refused.error });
    });
});

describe("finding the jobs it posted", () => {
    const pages = (summaries: JobSummary[], at: number) => (request: { url: URL }) => {
        const before = request.url.searchParams.get("before");
        const start = before === null ? 0 : summaries.findIndex((job) => job.id === before) + 1;
        const jobs = summaries.slice(start, start + at);
        return json({ jobs, next: start + at < summaries.length ? jobs[jobs.length - 1]!.id : null });
    };

    it("lists its account's jobs in the states asked for, a page after another, to the last", async () => {
        const summaries = ["job-3", "job-2", "job-1"].map((id) => summaryIn("queued", { id }));
        const { fetch, seen } = fakeFetch(pages(summaries, 2));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch });

        const listed = await all(client.list({ states: openStates }));

        expect(listed).toEqual(summaries);
        expect(seen.map((request) => [request.url.pathname, request.url.searchParams.getAll("state"), request.url.searchParams.get("before")])).toEqual([
            ["/pools/my-pool/jobs", [...openStates], null],
            ["/pools/my-pool/jobs", [...openStates], summaries[1]!.id],
        ]);
    });

    it("asks for every state when given none, and for no more pages once the caller stops", async () => {
        const summaries = ["job-3", "job-2", "job-1"].map((id) => summaryIn("succeeded", { id }));
        const { fetch, seen } = fakeFetch(pages(summaries, 2));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch });

        for await (const job of client.list()) if (job.id === summaries[0]!.id) break;

        expect(seen.map((request) => request.url.searchParams.getAll("state"))).toEqual([[]]);
    });

    it("asks for the jobs that carry every tag given, each once, on every page", async () => {
        const summaries = ["job-3", "job-2", "job-1"].map((id) => summaryIn("succeeded", { id }));
        const { fetch, seen } = fakeFetch(pages(summaries, 2));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch });
        const tags = ["my project", "my task"];

        await all(client.list({ tags: [...tags, tags[0]!] }));

        expect(seen.map((request) => [request.url.searchParams.getAll("tag"), request.url.searchParams.getAll("state")])).toEqual([
            [tags, []],
            [tags, []],
        ]);
    });
});
