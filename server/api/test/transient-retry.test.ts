// A store that fails for a moment is asked again, waiting longer each time or as long as it asks, but only with a call
// that is safe to repeat; one that keeps failing, or refuses for good, has its answer passed on.

import { describe, expect, it } from "vitest";
import type { FetchLike } from "../src/s3-store";
import { attemptsLimit, firstRetryMs, longestRetryAfterMs, retryTransient } from "../src/transient-retry";

/** A store that answers each call with the next of `answers`, the last one ever after; an Error is a broken connection. */
function storeAnswering(...answers: (number | Error | { status: number; retryAfter: string })[]) {
    const calls: string[] = [];
    const waits: number[] = [];
    const fetch: FetchLike = async (request) => {
        calls.push(request.method);
        const answer = answers[Math.min(calls.length, answers.length) - 1]!;
        if (answer instanceof Error) throw answer;
        if (typeof answer === "number") return new Response(null, { status: answer });
        return new Response(null, { status: answer.status, headers: { "Retry-After": answer.retryAfter } });
    };
    const retrying = retryTransient(fetch, async (ms) => {
        waits.push(ms);
    });
    return { calls, waits, retrying };
}

const lookup = () => new Request("https://store.test/files/a");

describe("a store that fails for a moment", () => {
    it.each([504, 503, 502, 500, 429, 408])("is asked again after HTTP %i, waiting longer each time, until it answers", async (status) => {
        const store = storeAnswering(status, status, 200);
        const response = await store.retrying(lookup());
        expect([response.status, store.calls.length, store.waits]).toEqual([200, 3, [firstRetryMs, firstRetryMs * 2]]);
    });

    it.each(["GET", "HEAD", "DELETE"])("is asked a %s again", async (method) => {
        const store = storeAnswering(504, 200);
        expect([(await store.retrying(new Request("https://store.test/files/a", { method }))).status, store.calls]).toEqual([200, [method, method]]);
    });

    it("is asked again after a broken connection", async () => {
        const store = storeAnswering(new TypeError("connection reset"), 200);
        expect([(await store.retrying(lookup())).status, store.calls.length]).toEqual([200, 2]);
    });

    it("has its last answer passed on once it failed every try", async () => {
        const store = storeAnswering(504);
        expect([(await store.retrying(lookup())).status, store.calls.length, store.waits.length]).toEqual([504, attemptsLimit, attemptsLimit - 1]);
    });

    it("has its last error thrown once every try broke", async () => {
        const store = storeAnswering(new TypeError("connection reset"));
        await expect(store.retrying(lookup())).rejects.toBeInstanceOf(TypeError);
        expect(store.calls.length).toBe(attemptsLimit);
    });

    it("is waited for as long as its Retry-After asks", async () => {
        const store = storeAnswering({ status: 429, retryAfter: "3" }, 200);
        await store.retrying(lookup());
        expect(store.waits).toEqual([3000]);
    });

    it("has its answer passed on when it asks to be left for longer than the server waits", async () => {
        const store = storeAnswering({ status: 503, retryAfter: String(longestRetryAfterMs / 1000 + 1) }, 200);
        expect([(await store.retrying(lookup())).status, store.calls.length, store.waits]).toEqual([503, 1, []]);
    });
});

describe("a call that isn't repeated", () => {
    it.each([404, 403, 401, 400])("is one the store refused with HTTP %i", async (status) => {
        const store = storeAnswering(status, 200);
        expect([(await store.retrying(lookup())).status, store.calls.length]).toEqual([status, 1]);
    });

    it.each([
        ["a PUT with a body", () => new Request("https://store.test/files/a", { method: "PUT", body: "bytes" })],
        ["a POST", () => new Request("https://store.test/files/a/createUploadSession", { method: "POST", body: "{}" })],
        ["a PATCH", () => new Request("https://store.test/files/a", { method: "PATCH", body: "{}" })],
    ])("is %s, which may have been done once already", async (_name, request) => {
        const store = storeAnswering(504, 200);
        expect([(await store.retrying(request())).status, store.calls.length]).toEqual([504, 1]);
    });

    it("is one whose caller stopped waiting", async () => {
        const stopped = new AbortController();
        stopped.abort();
        const store = storeAnswering(new TypeError("aborted"), 200);
        await expect(store.retrying(new Request("https://store.test/files/a", { signal: stopped.signal }))).rejects.toBeInstanceOf(TypeError);
        expect(store.calls.length).toBe(1);
    });
});
