import type { JobEvent, JobSummary, Progress } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { JobFailedError, TaivernsError } from "../src/api";
import { openStates, parseJobEvent, TaivernsClient } from "../src/client";
import { fakeFetch, jobIn, json, ScriptedSockets, summaryIn } from "./fakes";

const progressOf = (step: number): Progress => ({ stage: "run", step, steps: 3, message: null, preview: null });
const progressEvent = (step: number): JobEvent => ({ type: "progress", jobId: "job-1", attempt: 1, progress: progressOf(step) });

/** A client whose server answers GETs of the job with `job`, and whose WebSockets play `scripts`. */
function clientWith(scripts: (JobEvent[] | null | "error only")[], job = jobIn("running"), handle = (_: Request) => json(job)) {
    const sockets = new ScriptedSockets(scripts);
    const { fetch, seen } = fakeFetch((request) => handle(new Request(request.url, { method: request.method })));
    return { client: new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch, WebSocket: sockets.WebSocket }), sockets, seen };
}

async function all<T>(events: AsyncIterable<T>): Promise<T[]> {
    const taken: T[] = [];
    for await (const event of events) taken.push(event);
    return taken;
}

describe("events", () => {
    it("reads the job's events in order, until its end, over a WebSocket with the key", async () => {
        const script: JobEvent[] = [{ type: "state", job: jobIn("running") }, progressEvent(1), progressEvent(2), { type: "end", job: jobIn("succeeded") }];
        const { client, sockets } = clientWith([script]);

        const events = await all(client.events("job-1"));

        expect(events).toEqual(script);
        expect(sockets.opened).toEqual([{ url: "ws://taiverns.test/pools/my-pool/jobs/job-1/events", headers: { Authorization: "Bearer my-key" } }]);
    });

    it("follows the job again when the connection drops before its end", async () => {
        const first: JobEvent[] = [{ type: "state", job: jobIn("running") }, progressEvent(1)];
        const second: JobEvent[] = [{ type: "state", job: jobIn("running") }, progressEvent(2), { type: "end", job: jobIn("succeeded") }];
        const { client, sockets } = clientWith([first, second]);

        const events = await all(client.events("job-1"));

        expect(events).toEqual([...first, ...second]);
        expect(sockets.opened).toHaveLength(2);
    });

    it("ends with the job as the server holds it when the connection drops after the job ended", async () => {
        const ended = jobIn("failed", { error: { code: "lost", message: "the worker went away", retryable: false } });
        const { client, sockets } = clientWith([[{ type: "state", job: jobIn("running") }]], ended);

        const events = await all(client.events("job-1"));

        expect(events.at(-1)).toEqual({ type: "end", job: ended });
        expect(sockets.opened).toHaveLength(1);
    });

    it.each([null, "error only" as const])("says why the server refused to follow the job, when the job says it (socket: %s)", async (script) => {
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

    it("reads only the server's kinds of event", () => {
        const event = progressEvent(1);

        expect(parseJobEvent(JSON.stringify(event))).toEqual(event);
        expect(() => parseJobEvent(JSON.stringify({ type: "offer" }))).toThrow();
    });
});

describe("a posted job", () => {
    it("reports the worker's progress, and keeps the job's latest state", async () => {
        const ended = jobIn("succeeded", { result: { output: { text: "a watercolour" }, files: [] } });
        const { client } = clientWith([[{ type: "state", job: jobIn("queued") }, progressEvent(1), progressEvent(2), { type: "end", job: ended }]], jobIn("queued"));
        const job = await client.find("job-1");

        const progress = await all(job.progress());

        expect(progress).toEqual([progressOf(1), progressOf(2)]);
        expect(job.job).toEqual(ended);
    });

    it("gives its loot once it succeeded, with the output as the kind's own type", async () => {
        const output = { text: "a watercolour", seed: 42 };
        const ended = jobIn("succeeded", { result: { output, files: ["a".repeat(64)] } });
        const { client } = clientWith([[{ type: "state", job: jobIn("running") }, { type: "end", job: ended }]]);
        const job = await client.find("job-1");

        const result = await job.result<typeof output>();

        expect(result).toEqual(ended.result);
        expect(result.output.seed).toBe(output.seed);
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

        await client.post("image.edit", input, { model: "my-image-model@2", maxAttempts: 1, clientAwaySeconds: 600 });
        client.close();

        expect(seen[0]!.url.pathname).toBe("/pools/my-pool/jobs");
        expect(JSON.parse(new TextDecoder().decode(seen[0]!.body))).toEqual({ kind: "image.edit", input, files: [], model: "my-image-model@2", maxAttempts: 1, clientAwaySeconds: 600 });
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
});
