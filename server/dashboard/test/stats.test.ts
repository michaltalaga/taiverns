// A tAIvern's stats, from its tallies: narrowed, added up, broken down, compared and laid out by day. The tests compare
// with sums of the tallies they put in, never with words the code writes.

import type { AttemptOutcome, ModelRef, StatsTally } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addDays, addUp, averageMs, averageTodoMs, breakDown, byDay, crossTab, firstDay, narrow, statsRanges, valueOf } from "../src/stats";

const model: ModelRef = { name: "my-model", version: 3 };

function tally(fields: Partial<StatsTally> & { outcome: AttemptOutcome; attempts: number; ms: number }): StatsTally {
    return { day: "2026-12-20", kind: "image.generate", model, keyId: "my-quest-giver", worker: "my-peon", todos: fields.attempts, ...fields };
}

const done = (worker: string, attempts: number, ms: number, changes: Partial<StatsTally> = {}) => tally({ worker, outcome: "succeeded", attempts, ms, ...changes });

describe("a tAIvern's stats", () => {
    it("add up runs by how they ended, and take averages over the runs done alone", () => {
        const totals = addUp([
            done("my-peon", 2, 40_000, { todos: 8 }),
            tally({ outcome: "failed", attempts: 1, ms: 5_000 }),
            tally({ outcome: "lost", attempts: 1, ms: 61_000 }),
            tally({ outcome: "timedOut", attempts: 1, ms: 90_000 }),
            tally({ outcome: "cancelled", attempts: 2, ms: 4_000 }),
        ]);
        expect(totals).toEqual({ attempts: 7, done: 2, failed: 1, lost: 2, cancelled: 2, doneTodos: 8, doneMs: 40_000, busyMs: 200_000 });
        expect([averageMs(totals), averageTodoMs(totals)]).toEqual([20_000, 5_000]);
        expect([averageMs(addUp([])), averageTodoMs(addUp([tally({ outcome: "failed", attempts: 1, ms: 1 })]))]).toEqual([null, null]);
    });

    it("narrow to the values picked, one for each thing at most", () => {
        const noModel = done("my-peon", 1, 1, { model: null });
        const other = done("other-peon", 1, 1, { kind: "image.edit" });
        const all = [done("my-peon", 1, 1), noModel, other];
        expect(narrow(all, {})).toEqual(all);
        expect(narrow(all, { worker: "other-peon" })).toEqual([other]);
        expect(narrow(all, { model: valueOf(noModel, "model") })).toEqual([noModel]);
        expect(narrow(all, { worker: "my-peon", kind: "image.edit" })).toEqual([]);
        // A model's versions are told apart.
        expect(valueOf(done("my-peon", 1, 1, { model: { ...model, version: 4 } }), "model")).not.toBe(valueOf(all[0]!, "model"));
    });

    it("break down by any one thing, the busiest first", () => {
        const rows = breakDown([done("fast-peon", 3, 30_000), done("slow-peon", 1, 50_000), tally({ worker: "slow-peon", outcome: "failed", attempts: 1, ms: 10_000 })], "worker");
        expect(rows.map((row) => [row.value, row.totals.attempts, row.totals.busyMs])).toEqual([["slow-peon", 2, 60_000], ["fast-peon", 3, 30_000]]);
    });

    it("compare two things: the totals where each pair meets, and none where none ran", () => {
        const matrix = crossTab([done("fast-peon", 2, 20_000), done("slow-peon", 1, 30_000), done("slow-peon", 1, 90_000, { kind: "mesh.generate" })], "kind", "worker");
        expect([matrix.rows, matrix.columns]).toEqual([["mesh.generate", "image.generate"], ["slow-peon", "fast-peon"]]);
        expect(averageMs(matrix.cell("image.generate", "fast-peon")!)).toBe(10_000);
        expect(averageMs(matrix.cell("image.generate", "slow-peon")!)).toBe(30_000);
        expect(matrix.cell("mesh.generate", "fast-peon")).toBeNull();
    });

    it("lay out every day of a span, those with no runs too", () => {
        const days = byDay([done("my-peon", 2, 1, { day: "2026-12-18" }), done("my-peon", 1, 1, { day: "2026-12-20" }), done("other-peon", 4, 1, { day: "2026-12-20" })], "2026-12-17", "2026-12-20");
        expect(days.map((day) => [day.day, day.totals.attempts])).toEqual([["2026-12-17", 0], ["2026-12-18", 2], ["2026-12-19", 0], ["2026-12-20", 5]]);
        expect(byDay([], "2026-12-31", "2027-01-01").map((day) => day.day)).toEqual(["2026-12-31", "2027-01-01"]);
    });

    it("count a span back from today, today among its days, or take every day", () => {
        for (const range of statsRanges) {
            const first = firstDay(range, "2026-12-20");
            if (range.days === null) expect(first).toBeNull();
            else expect(byDay([], first!, "2026-12-20")).toHaveLength(range.days);
        }
        expect(addDays("2026-03-01", -1)).toBe("2026-02-28");
    });
});
