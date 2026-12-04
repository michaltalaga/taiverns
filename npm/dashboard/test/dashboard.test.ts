// The dashboard's own logic: its addresses, the words it shows, times and sizes, and telling pictures apart.

import { describe, expect, it } from "vitest";
import { ago, between, bytes, duration } from "../src/format";
import { pictureType } from "../src/pictures";
import { href, parseRoute, type Route } from "../src/router";
import { ordinal, requirements, waitingReason } from "../src/words";

describe("addresses", () => {
    it("reads each page from its address, and writes it back", () => {
        const routes: [string, Route][] = [
            ["#/", { page: "home" }],
            ["#/pools/pool-1", { page: "pool", poolId: "pool-1", tab: "board" }],
            ["#/pools/pool-1/workers", { page: "pool", poolId: "pool-1", tab: "workers" }],
            ["#/pools/pool-1/jobs", { page: "pool", poolId: "pool-1", tab: "jobs" }],
            ["#/pools/pool-1/members", { page: "pool", poolId: "pool-1", tab: "members" }],
            ["#/pools/pool-1/jobs/job-7", { page: "job", poolId: "pool-1", jobId: "job-7" }],
            ["#/keys", { page: "keys" }],
            ["#/accounts", { page: "accounts" }],
        ];
        for (const [address, route] of routes) {
            expect([address, parseRoute(address)]).toEqual([address, route]);
            expect([route, href(route)]).toEqual([route, address]);
        }
        expect(parseRoute("")).toEqual({ page: "home" });
        expect(parseRoute("#/pools/pool-1/cellar")).toEqual({ page: "notFound" });
        expect(parseRoute("#/pools/a%20pool")).toEqual({ page: "pool", poolId: "a pool", tab: "board" });
    });
});

describe("words", () => {
    it("says why a quest waits", () => {
        expect(waitingReason("noWorkers", "image.edit", {})).toBe("No peon is online in this tAIvern.");
        expect(waitingReason("noPlugin", "mesh.generate", {})).toBe("No peon online can run mesh.generate quests.");
        expect(waitingReason("requirements", "image.edit", { gpu: ["cuda"], vramGb: 24 })).toBe("Peons that run image.edit are online, but none has a cuda GPU with 24 GB.");
        expect(waitingReason("busy", "image.edit", {})).toBe("Waiting for a free peon.");
    });

    it("says what a quest needs", () => {
        expect(requirements({})).toBeNull();
        expect(requirements({ gpu: ["cuda", "vulkan"], vramGb: 8, ramGb: 16 })).toBe("a cuda or vulkan GPU with 8 GB, 16 GB of RAM");
        expect(requirements({ ramGb: 4 })).toBe("4 GB of RAM");
    });

    it("counts places in line", () => {
        expect([1, 2, 3, 4, 11, 12, 13, 21, 102, 111].map(ordinal)).toEqual(["1st", "2nd", "3rd", "4th", "11th", "12th", "13th", "21st", "102nd", "111th"]);
    });
});

describe("times and sizes", () => {
    const now = Date.UTC(2026, 11, 4, 12, 0, 0);
    const before = (seconds: number) => new Date(now - seconds * 1000).toISOString();

    it("says how long ago", () => {
        expect([2, 12, 300, 3 * 3600, 3 * 86400].map((seconds) => ago(before(seconds), now))).toEqual(["just now", "12 s ago", "5 min ago", "3 h ago", "3 days ago"]);
        expect(ago(before(-40), now)).toBe("in 40 s");
    });

    it("says how long", () => {
        expect([850, 42_000, 92_000, 120_000, 7_500_000, 7_200_000].map(duration)).toEqual(["850 ms", "42 s", "1 min 32 s", "2 min", "2 h 5 min", "2 h"]);
        expect(between(before(90), before(0), now)).toBe("1 min 30 s");
        expect(between(before(30), null, now)).toBe("30 s");
    });

    it("says how big", () => {
        expect([512, 34_000, 2_400_000, 12_000_000_000].map(bytes)).toEqual(["512 B", "34 KB", "2.4 MB", "12 GB"]);
    });
});

describe("pictures", () => {
    it("knows a picture by its first bytes", () => {
        const ascii = (text: string) => [...text].map((character) => character.charCodeAt(0));
        expect(pictureType(new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a]))?.type).toBe("image/png");
        expect(pictureType(new Uint8Array([0xff, 0xd8, 0xff, 0xe0]))?.type).toBe("image/jpeg");
        expect(pictureType(new Uint8Array([...ascii("RIFF"), 0, 0, 0, 0, ...ascii("WEBP")]))?.extension).toBe("webp");
        expect(pictureType(new Uint8Array(ascii("GIF89a")))?.type).toBe("image/gif");
        expect(pictureType(new Uint8Array(ascii("{\"a\": 1}")))).toBeNull();
    });
});
