// A tAIvern's Stats tab: what its peons ran over the last days, or all time, and how long it took: added up, day by day,
// broken down by kind, model, peon or quest giver, and two of them compared, such as each kind's time on each peon. A
// click on a row narrows everything to it, and what it is narrowed to is in the address, so that a peon's name elsewhere
// links to its stats. The numbers are the board's tallies (CONTEXT.md, decision 78), read once when the tab opens or the
// span changes.

import type { StatsTally } from "@taiverns/shared";
import { useMemo, useState } from "preact/hooks";
import { api } from "../api";
import { KindIcon } from "../components/kind-icon";
import { Empty, ErrorNote, Loading, Section, Tile } from "../components/ui";
import type { PoolNames } from "../context";
import { duration, roughDuration } from "../format";
import { useLoad } from "../hooks";
import { href } from "../router";
import { addUp, averageMs, averageTodoMs, breakDown, byDay, crossTab, type DayTotals, dayOf, firstDay, narrow, type StatsDimension, statsDimensions, type StatsFilter, type StatsRange, statsRanges, type Totals } from "../stats";

const dimensionLabels: Record<StatsDimension, string> = { kind: "Kind", model: "Model", worker: "Peon", keyId: "Quest giver" };

/** The span the tab opens on. */
const defaultRange = statsRanges[1]!;

/** What a value of a dimension is called on the page. */
function nameOf(dimension: StatsDimension, value: string, names: PoolNames): string {
    if (dimension === "model") return value === "" ? "no model" : value;
    if (dimension === "kind") return value;
    return names.key(value);
}

/** A value's name, as a table heads a row or column with it: a kind with its icon. */
function ValueName({ dimension, value, names }: { dimension: StatsDimension; value: string; names: PoolNames }) {
    if (dimension !== "kind") return <>{nameOf(dimension, value, names)}</>;
    return (
        <span class="stats-kind">
            <KindIcon kind={value} />
            {value}
        </span>
    );
}

const plural = (count: number, one: string, many = `${one}s`) => `${count} ${count === 1 ? one : many}`;

/** "12 s", or a dash where there is nothing to take an average of. */
const time = (ms: number | null) => (ms === null ? "–" : duration(ms));

/** `only`: what the tab is narrowed to, by its address; a click narrows it further, or widens it, by going to another. */
export function StatsTab({ poolId, only, names, now }: { poolId: string; only: StatsFilter; names: PoolNames; now: number }) {
    const [range, setRange] = useState<StatsRange>(defaultRange);
    const [chosenGroupBy, setGroupBy] = useState<StatsDimension>("kind");
    // The breakdown moves on to what it isn't narrowed by yet, since it would show one row.
    const groupBy = only[chosenGroupBy] === undefined ? chosenGroupBy : (statsDimensions.find((each) => only[each] === undefined) ?? chosenGroupBy);
    const today = dayOf(now);
    const since = firstDay(range, today);
    const loaded = useLoad(() => api.stats(poolId, since), [poolId, since]);
    const tallies = useMemo(() => narrow(loaded.data?.tallies ?? [], only), [loaded.data, only]);
    const show = (filter: StatsFilter) => {
        window.location.hash = href({ page: "pool", poolId, tab: "stats", only: filter });
    };
    const narrowTo = (dimension: StatsDimension, value: string) => show({ ...only, [dimension]: value });
    const widen = (dimension: StatsDimension) => {
        const { [dimension]: _, ...rest } = only;
        show(rest);
    };
    return (
        <div class="stats">
            <div class="filters stats-toolbar" role="group" aria-label="Span">
                {statsRanges.map((entry) => (
                    <button key={entry.label} type="button" class={entry === range ? "filter filter-current" : "filter"} aria-pressed={entry === range} onClick={() => setRange(entry)}>
                        {entry.label}
                    </button>
                ))}
            </div>
            {Object.keys(only).length > 0 && (
                <p class="filter-note" role="status">
                    Only
                    {statsDimensions.filter((dimension) => only[dimension] !== undefined).map((dimension) => (
                        <span key={dimension} class="stats-narrowed">
                            <span class="muted">{dimensionLabels[dimension]}</span> {nameOf(dimension, only[dimension]!, names)}
                            <button type="button" class="stats-widen" aria-label={`Show every ${dimensionLabels[dimension].toLowerCase()}`} onClick={() => widen(dimension)}>
                                ×
                            </button>
                        </span>
                    ))}
                    <button type="button" class="button button-small" onClick={() => show({})}>
                        Clear
                    </button>
                </p>
            )}
            <ErrorNote error={loaded.error} />
            {loaded.data === null && loaded.error === null && <Loading />}
            {loaded.data !== null && tallies.length === 0 && (
                <Empty title={range.days === null ? "No quest has ended here yet." : `No quest ended here in the last ${range.days} days.`}>
                    {Object.keys(only).length > 0 && <p>Clear what the stats are narrowed to, to see the rest.</p>}
                </Empty>
            )}
            {tallies.length > 0 && (
                <>
                    <Summary totals={addUp(tallies)} />
                    <DayChart days={byDay(tallies, since ?? tallies.reduce((first, tally) => (tally.day < first ? tally.day : first), today), today)} />
                    <BreakdownTable tallies={tallies} groupBy={groupBy} onGroupBy={setGroupBy} filter={only} names={names} onNarrow={narrowTo} />
                    <Comparison tallies={tallies} names={names} />
                    <p class="muted small stats-note">
                        A run is one peon's try at a quest, from when it was offered to when it ended: a quest tried again counts once for each try. Days are counted in UTC.
                    </p>
                </>
            )}
        </div>
    );
}

function Summary({ totals }: { totals: Totals }) {
    const failed = totals.failed + totals.lost;
    const todo = averageTodoMs(totals);
    return (
        <div class="tiles stats-tiles">
            <Tile label="Runs" value={totals.attempts} hint={totals.cancelled > 0 ? `${totals.cancelled} cancelled` : "none cancelled"} />
            <Tile label="Done" value={totals.done} tone={totals.done > 0 ? "good" : undefined} hint={`${Math.round((totals.done / totals.attempts) * 100)}% of runs`} />
            <Tile label="Failed" value={failed} tone={failed > 0 ? "bad" : undefined} hint={totals.lost > 0 ? `${totals.lost} lost or timed out` : "none lost"} />
            <Tile label="Average run" value={time(averageMs(totals))} hint={todo === null ? "none done" : `${duration(todo)} a todo`} />
            <Tile label="Peon time" value={roughDuration(totals.busyMs)} hint="every run together" />
        </div>
    );
}

/** A day's date, short, in the reader's language: the tallies' days are UTC's. */
function dayLabel(day: string): string {
    return new Date(`${day}T00:00:00Z`).toLocaleDateString(undefined, { month: "short", day: "numeric", timeZone: "UTC" });
}

function dayLine({ day, totals }: DayTotals): string {
    if (totals.attempts === 0) return `${dayLabel(day)}: no runs`;
    const parts = [plural(totals.attempts, "run"), `${totals.done} done`, totals.failed + totals.lost > 0 && `${totals.failed + totals.lost} failed`, totals.cancelled > 0 && `${totals.cancelled} cancelled`, averageMs(totals) !== null && `${time(averageMs(totals))} on average`];
    return `${dayLabel(day)}: ${parts.filter(Boolean).join(" · ")}`;
}

/** The runs of each day, stacked by how they ended, with the day under the pointer told in words above the bars. */
function DayChart({ days }: { days: DayTotals[] }) {
    const [pointed, setPointed] = useState<DayTotals | null>(null);
    const most = Math.max(...days.map((day) => day.totals.attempts));
    const share = (count: number) => `${(count / most) * 100}%`;
    return (
        <Section title="Runs by day">
            <div class="card stats-chart">
                <div class="stats-legend">
                    <span class="stats-key stats-key-good">Done</span>
                    <span class="stats-key stats-key-bad">Failed</span>
                    <span class="stats-key stats-key-quiet">Cancelled</span>
                    <span class="stats-readout" aria-live="polite">{pointed === null ? `at most ${plural(most, "run")} a day` : dayLine(pointed)}</span>
                </div>
                <div class="stats-bars" onPointerLeave={() => setPointed(null)}>
                    {days.map((day) => (
                        <div key={day.day} class="stats-day" role="img" aria-label={dayLine(day)} title={dayLine(day)} onPointerEnter={() => setPointed(day)}>
                            <div class="stats-stack">
                                {day.totals.cancelled > 0 && <span class="stats-segment stats-quiet" style={{ height: share(day.totals.cancelled) }} />}
                                {day.totals.failed + day.totals.lost > 0 && <span class="stats-segment stats-bad" style={{ height: share(day.totals.failed + day.totals.lost) }} />}
                                {day.totals.done > 0 && <span class="stats-segment stats-good" style={{ height: share(day.totals.done) }} />}
                            </div>
                        </div>
                    ))}
                </div>
                <div class="stats-axis">
                    <span>{dayLabel(days[0]!.day)}</span>
                    <span>{dayLabel(days[days.length - 1]!.day)}</span>
                </div>
            </div>
        </Section>
    );
}

function BreakdownTable({ tallies, groupBy, onGroupBy, filter, names, onNarrow }: { tallies: StatsTally[]; groupBy: StatsDimension; onGroupBy: (dimension: StatsDimension) => void; filter: StatsFilter; names: PoolNames; onNarrow: (dimension: StatsDimension, value: string) => void }) {
    const rows = breakDown(tallies, groupBy);
    const busiest = Math.max(...rows.map((row) => row.totals.busyMs), 1);
    return (
        <Section title="Breakdown">
            <div class="filters" role="group" aria-label="Break down by">
                {statsDimensions.map((dimension) => (
                    <button key={dimension} type="button" class={dimension === groupBy ? "filter filter-current" : "filter"} aria-pressed={dimension === groupBy} onClick={() => onGroupBy(dimension)}>
                        By {dimensionLabels[dimension].toLowerCase()}
                    </button>
                ))}
            </div>
            <div class="card stats-table-card">
                <table class="stats-table">
                    <thead>
                        <tr>
                            <th scope="col">{dimensionLabels[groupBy]}</th>
                            <th scope="col" class="number">Runs</th>
                            <th scope="col" class="number">Done</th>
                            <th scope="col" class="number">Failed</th>
                            <th scope="col" class="number" title="The mean time of a run done">Average</th>
                            <th scope="col" class="number" title="The mean time of a todo, in the runs done">A todo</th>
                            <th scope="col" class="stats-busy" title="The time of every run together">Peon time</th>
                        </tr>
                    </thead>
                    <tbody>
                        {rows.map(({ value, totals }) => (
                            <tr key={value}>
                                <th scope="row">
                                    {filter[groupBy] === undefined
                                        ? (
                                            <button type="button" class="stats-pick" title="Show only this" onClick={() => onNarrow(groupBy, value)}>
                                                <ValueName dimension={groupBy} value={value} names={names} />
                                            </button>
                                        )
                                        : <ValueName dimension={groupBy} value={value} names={names} />}
                                </th>
                                <td class="number">{totals.attempts}</td>
                                <td class="number">{totals.done}</td>
                                <td class={totals.failed + totals.lost > 0 ? "number stats-bad-text" : "number"}>{totals.failed + totals.lost}</td>
                                <td class="number">{time(averageMs(totals))}</td>
                                <td class="number">{time(averageTodoMs(totals))}</td>
                                <td class="stats-busy">
                                    <span class="stats-share" aria-hidden="true">
                                        <span style={{ width: `${(totals.busyMs / busiest) * 100}%` }} />
                                    </span>
                                    {roughDuration(totals.busyMs)}
                                </td>
                            </tr>
                        ))}
                    </tbody>
                </table>
            </div>
        </Section>
    );
}

/** One dimension against another: the average time of a run done where each pair meets, such as each kind on each peon. */
function Comparison({ tallies, names }: { tallies: StatsTally[]; names: PoolNames }) {
    const [rows, setRows] = useState<StatsDimension>("kind");
    const [columns, setColumns] = useState<StatsDimension>("worker");
    const matrix = crossTab(tallies, rows, columns);
    const pick = (label: string, id: string, value: StatsDimension, other: StatsDimension, onPick: (dimension: StatsDimension) => void) => (
        <div class="list-filter">
            <label for={id}>{label}</label>
            <select id={id} value={value} onChange={(event) => onPick((event.target as HTMLSelectElement).value as StatsDimension)}>
                {statsDimensions.map((dimension) => (
                    <option key={dimension} value={dimension} disabled={dimension === other}>
                        {dimensionLabels[dimension]}
                    </option>
                ))}
            </select>
        </div>
    );
    return (
        <Section title="Average run, compared">
            <div class="list-filters stats-compare-picks">
                {pick("Rows", "stats-rows", rows, columns, setRows)}
                {pick("Columns", "stats-columns", columns, rows, setColumns)}
            </div>
            <div class="card stats-table-card">
                <table class="stats-table stats-matrix">
                    <thead>
                        <tr>
                            <th scope="col">{dimensionLabels[rows]}</th>
                            {matrix.columns.map((column) => (
                                <th key={column} scope="col" class="number">
                                    <ValueName dimension={columns} value={column} names={names} />
                                </th>
                            ))}
                        </tr>
                    </thead>
                    <tbody>
                        {matrix.rows.map((row) => (
                            <tr key={row}>
                                <th scope="row">
                                    <ValueName dimension={rows} value={row} names={names} />
                                </th>
                                {matrix.columns.map((column) => <MatrixCell key={column} totals={matrix.cell(row, column)} />)}
                            </tr>
                        ))}
                    </tbody>
                </table>
            </div>
        </Section>
    );
}

/** "3 runs", "4 of 5 runs done", "1 run, none done". */
function runsDone(totals: Totals): string {
    if (totals.done === totals.attempts) return plural(totals.attempts, "run");
    return totals.done === 0 ? `${plural(totals.attempts, "run")}, none done` : `${totals.done} of ${plural(totals.attempts, "run")} done`;
}

function MatrixCell({ totals }: { totals: Totals | null }) {
    if (totals === null) return <td class="number muted">–</td>;
    return (
        <td class="number">
            <span class="stats-cell-time">{time(averageMs(totals))}</span>
            <span class="stats-cell-runs muted">{runsDone(totals)}</span>
        </td>
    );
}
