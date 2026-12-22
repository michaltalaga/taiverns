// What the dashboard does for a peon's page in its frame (src/peon-frame.ts): it passes on what the page asks, and nothing
// that isn't one of the page's messages.

import type { PageAnswer, PageRequest } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { answerFrame, framedPage, type FrameHost, textOf } from "../src/peon-frame";

interface Calls {
    asked: PageRequest[];
    questions: string[];
    heights: number[];
}

function host(answer: () => Promise<PageAnswer>, yes = false): { host: FrameHost; calls: Calls } {
    const calls: Calls = { asked: [], questions: [], heights: [] };
    return {
        calls,
        host: {
            ask: (request) => {
                calls.asked.push(request);
                return answer();
            },
            confirm: (question) => {
                calls.questions.push(question);
                return yes;
            },
            resize: (height) => calls.heights.push(height),
        },
    };
}

/** Bytes that aren't text, as a picture's. */
const bytes = [137, 80, 78, 71, 0, 255];
const picture: PageAnswer = { status: 200, contentType: "image/png", body: btoa(String.fromCharCode(...bytes)) };

describe("a peon's page in its frame", () => {
    it("is given the peon's answer to what it asked, as bytes, whatever its status", async () => {
        for (const status of [200, 412]) {
            const { host: dashboard, calls } = host(async () => ({ ...picture, status }));
            const answer = await answerFrame({ type: "request", id: 4, method: "GET", path: "pictures/1" }, dashboard);
            expect(calls.asked).toEqual([{ method: "GET", path: "pictures/1", body: null }]);
            expect(answer).toMatchObject({ type: "answer", id: 4, status, contentType: "image/png" });
            expect([...new Uint8Array((answer as { body: ArrayBuffer }).body)]).toEqual(bytes);
        }
    });

    it("is told when the peon gave no answer", async () => {
        const { host: dashboard } = host(() => Promise.reject(new Error("The worker is offline.")));
        expect(await answerFrame({ type: "request", id: 5, method: "POST", path: "plugins/my-plugin", body: { on: true } }, dashboard)).toMatchObject({ type: "unanswered", id: 5 });
    });

    it("has the user asked, and is told what they said; and says how high it is", async () => {
        for (const yes of [true, false]) {
            const { host: dashboard, calls } = host(async () => picture, yes);
            expect(await answerFrame({ type: "confirm", id: 6, question: "Delete it?" }, dashboard)).toEqual({ type: "confirmed", id: 6, yes });
            expect(await answerFrame({ type: "size", height: 1200 }, dashboard)).toBeNull();
            expect(calls).toEqual({ asked: [], questions: ["Delete it?"], heights: [1200] });
        }
    });

    it("has nothing done for a message that isn't one of its own", async () => {
        const { host: dashboard, calls } = host(async () => picture);
        for (const message of [null, "size", {}, { type: "request", id: 1, method: "PUT", path: "setup" }, { type: "request", method: "GET", path: "setup" }, { type: "request", id: 1, method: "GET" }, { type: "size", height: "100%" }, { type: "confirm", id: 1 }]) {
            expect(await answerFrame(message, dashboard)).toBeNull();
        }
        expect(calls).toEqual({ asked: [], questions: [], heights: [] });
    });

    it("comes under its policy, and its text as the peon wrote it", () => {
        const html = "<!doctype html><title>Peon: a tavern’s</title>";
        const answer: PageAnswer = { status: 200, contentType: "text/html; charset=utf-8", body: Buffer.from(html).toString("base64") };
        expect(textOf(answer)).toBe(html);
        expect(framedPage(html).endsWith(html)).toBe(true);
        expect(framedPage(html)).toMatch(/^<meta http-equiv="Content-Security-Policy" content="default-src 'none';/);
    });
});
