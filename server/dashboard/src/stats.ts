// A tAIvern's stats, as its Stats tab shows them: the tallies of its ended attempts (`GET /pools/{pool}/stats`), narrowed
// to what the reader picked, added up, and broken down by kind, model, peon or quest giver, or by two of them at once.

import type { AttemptOutcome, StatsTally } from "@taiverns/shared";
import { versionLabel } from "./words";

/** What the tallies are broken down and narrowed by. */
export type StatsDimension = "kind" | "model" | "worker" | "keyId";

export const statsDimensions: readonly StatsDimension[] = ["kind", "model", "worker", "keyId"];

/** The value a tally has in a dimension: a kind, a model version ("" for none), or a peon's or quest giver's key id. */
export function valueOf(tally: StatsTally, dimension: StatsDimension): string {
    if (dimension === "model") return tally.model === null ? "" : versionLabel(tally.model);
    return tally[dimension];
}

/** The values the tallies are narrowed to, one at most for each dimension. */
export type StatsFilter = Partial<Record<StatsDimension, string>>;

export function narrow(tallies: readonly StatsTally[], filter: StatsFilter): StatsTally[] {
    const picked = Object.entries(filter) as [StatsDimension, string][];
    return tallies.filter((tally) => picked.every(([dimension, value]) => valueOf(tally, dimension) === value));
}

/** How a set of attempts went, added up. */
export interface Totals {
    attempts: number;
    done: number;
    failed: number;
    /** Lost (the peon went quiet) or timed out. */
    lost: number;
    cancelled: number;
    /** The todos of the attempts done, and their time: what an average is taken of. */
    doneTodos: number;
    doneMs: number;
    /** The time of every attempt, however it ended: how long the peons were busy. */
    busyMs: number;
}

const outcomeCounts: Record<AttemptOutcome, "done" | "failed" | "lost" | "cancelled"> = {
    succeeded: "done",
    failed: "failed",
    lost: "lost",
    timedOut: "lost",
    cancelled: "cancelled",
};

export function emptyTotals(): Totals {
    return { attempts: 0, done: 0, failed: 0, lost: 0, cancelled: 0, doneTodos: 0, doneMs: 0, busyMs: 0 };
}

export function addUp(tallies: readonly StatsTally[]): Totals {
    const totals = emptyTotals();
    for (const tally of tallies) {
        totals.attempts += tally.attempts;
        totals[outcomeCounts[tally.outcome]] += tally.attempts;
        totals.busyMs += tally.ms;
        if (tally.outcome === "succeeded") {
            totals.doneTodos += tally.todos;
            totals.doneMs += tally.ms;
        }
    }
    return totals;
}

/** The mean time of a done attempt, from its offer to its end; null before the first. */
export function averageMs(totals: Totals): number | null {
    return totals.done === 0 ? null : totals.doneMs / totals.done;
}

/** The mean time of a todo, in the attempts done; null before the first. */
export function averageTodoMs(totals: Totals): number | null {
    return totals.doneTodos === 0 ? null : totals.doneMs / totals.doneTodos;
}

/** The tallies grouped by a key of each, in the order the keys first come. */
function groupBy(tallies: readonly StatsTally[], keyOf: (tally: StatsTally) => string): Map<string, StatsTally[]> {
    const grouped = new Map<string, StatsTally[]>();
    for (const tally of tallies) {
        const key = keyOf(tally);
        grouped.set(key, [...(grouped.get(key) ?? []), tally]);
    }
    return grouped;
}

export interface Breakdown {
    value: string;
    totals: Totals;
}

/** The tallies by their value in a dimension, the busiest first, then by value. */
export function breakDown(tallies: readonly StatsTally[], dimension: StatsDimension): Breakdown[] {
    return [...groupBy(tallies, (tally) => valueOf(tally, dimension))].map(([value, group]) => ({ value, totals: addUp(group) })).sort((a, b) => b.totals.busyMs - a.totals.busyMs || a.value.localeCompare(b.value));
}

/** Two dimensions at once: a row for each value of one, a column for each of the other, and the totals where they meet. */
export interface Matrix {
    rows: string[];
    columns: string[];
    /** The totals of the attempts with both values; null where none has. */
    cell(row: string, column: string): Totals | null;
}

export function crossTab(tallies: readonly StatsTally[], rows: StatsDimension, columns: StatsDimension): Matrix {
    const at = (row: string, column: string) => JSON.stringify([row, column]);
    const cells = new Map([...groupBy(tallies, (tally) => at(valueOf(tally, rows), valueOf(tally, columns)))].map(([key, group]) => [key, addUp(group)]));
    return {
        rows: breakDown(tallies, rows).map((entry) => entry.value),
        columns: breakDown(tallies, columns).map((entry) => entry.value),
        cell: (row, column) => cells.get(at(row, column)) ?? null,
    };
}

export interface DayTotals {
    /** `YYYY-MM-DD`, in UTC, as the tallies count days. */
    day: string;
    totals: Totals;
}

const dayMs = 24 * 60 * 60 * 1000;

/** The day of an instant, in UTC, as `YYYY-MM-DD`. */
export function dayOf(at: number): string {
    return new Date(at).toISOString().slice(0, 10);
}

/** The day `days` after the day given (before it, for a negative number). */
export function addDays(day: string, days: number): string {
    return dayOf(Date.parse(`${day}T00:00:00Z`) + days * dayMs);
}

/** Every day from `first` to `last`, each with the tallies of the day added up: a day with none counts none. */
export function byDay(tallies: readonly StatsTally[], first: string, last: string): DayTotals[] {
    const grouped = groupBy(tallies, (tally) => tally.day);
    const days: DayTotals[] = [];
    for (let day = first; day <= last; day = addDays(day, 1)) days.push({ day, totals: addUp(grouped.get(day) ?? []) });
    return days;
}

/** The spans the Stats tab offers: the last so many days, today among them, or every day. */
export interface StatsRange {
    label: string;
    /** How many days, today among them; null for every day the tAIvern has. */
    days: number | null;
}

export const statsRanges: readonly StatsRange[] = [
    { label: "7 days", days: 7 },
    { label: "30 days", days: 30 },
    { label: "90 days", days: 90 },
    { label: "All time", days: null },
];

/** The first day of a span that ends `today`; null for every day. */
export function firstDay(range: StatsRange, today: string): string | null {
    return range.days === null ? null : addDays(today, 1 - range.days);
}
