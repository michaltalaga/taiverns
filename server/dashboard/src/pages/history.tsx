// A tAIvern's history: its quests, newest first, a page at a time, by state, and by the peon, kind, model and tag each
// quest has, each chosen from a list of those its quests have.

import type { JobPage, JobState, WorkerStatus } from "@taiverns/shared";
import { useEffect, useState } from "preact/hooks";
import { api } from "../api";
import { JobRow } from "../components/jobs";
import { Empty, ErrorNote, Loading } from "../components/ui";
import type { PoolNames } from "../context";
import { useLoad } from "../hooks";
import { historyPeons } from "../peons";

const states: { label: string; states: JobState[] }[] = [
    { label: "All", states: [] },
    { label: "Waiting", states: ["queued"] },
    { label: "In progress", states: ["leased", "running"] },
    { label: "Done", states: ["succeeded"] },
    { label: "Failed", states: ["failed"] },
    { label: "Cancelled", states: ["cancelled"] },
];

/** What the list is narrowed to, besides the state: each a value from its list, or "" for any. */
interface Chosen {
    peon: string;
    kind: string;
    model: string;
    tag: string;
}

const anything: Chosen = { peon: "", kind: "", model: "", tag: "" };

/** How often the lists of kinds, models and tags are read again: new ones come only with new quests. */
const filterValuesRefreshMs = 30_000;

export function HistoryTab({ poolId, names, workers, now }: { poolId: string; names: PoolNames; workers: readonly WorkerStatus[]; now: number }) {
    const [state, setState] = useState(0);
    const [chosen, setChosen] = useState<Chosen>(anything);
    const [before, setBefore] = useState<string[]>([]);
    const values = useLoad(() => api.jobFilters(poolId), [poolId], filterValuesRefreshMs);
    const filter = { states: states[state]!.states, kind: orNull(chosen.kind), model: orNull(chosen.model), tags: chosen.tag === "" ? [] : [chosen.tag], worker: orNull(chosen.peon) };
    const pages = useLoad(
        async () => {
            const loaded = [await api.jobs(poolId, filter, null)];
            for (const cursor of before) loaded.push(await api.jobs(poolId, filter, cursor));
            return loaded;
        },
        [poolId, state, chosen, before.length],
        before.length === 0 ? 5_000 : null,
    );
    const choose = (change: Partial<Chosen>) => {
        setChosen({ ...chosen, ...change });
        setBefore([]);
    };
    // What was shown stays while older pages load, so that the list doesn't blank out and lose its place.
    const [shown, setShown] = useState<{ state: number; chosen: Chosen; pages: JobPage[] } | null>(null);
    useEffect(() => {
        if (pages.data !== null) setShown({ state, chosen, pages: pages.data });
    }, [pages.data]);
    const current = pages.data ?? (shown?.state === state && shown.chosen === chosen ? shown.pages : null);
    const jobs = (current ?? []).flatMap((page) => page.jobs);
    const next = current?.[current.length - 1]?.next ?? null;
    const peons = historyPeons(names.keys, workers, poolId, (id) => names.key(id));
    return (
        <>
            <div class="filters" role="group" aria-label="Show">
                {states.map((entry, index) => (
                    <button
                        key={entry.label}
                        type="button"
                        class={index === state ? "filter filter-current" : "filter"}
                        aria-pressed={index === state}
                        onClick={() => {
                            setState(index);
                            setBefore([]);
                        }}
                    >
                        {entry.label}
                    </button>
                ))}
            </div>
            <div class="list-filters">
                <ListFilter id="history-peon" label="Peon" any="Any peon" value={chosen.peon} options={peons.map((id) => ({ value: id, label: names.key(id) }))} onChange={(peon) => choose({ peon })} />
                <ListFilter id="history-kind" label="Kind" any="Any kind" value={chosen.kind} options={named(values.data?.kinds)} onChange={(kind) => choose({ kind })} />
                <ListFilter id="history-model" label="Model" any="Any model" value={chosen.model} options={named(values.data?.models)} onChange={(model) => choose({ model })} />
                <ListFilter id="history-tag" label="Tag" any="Any tag" value={chosen.tag} options={named(values.data?.tags)} onChange={(tag) => choose({ tag })} />
            </div>
            <ErrorNote error={pages.error ?? values.error} />
            {current === null && pages.error === null && <Loading />}
            {current !== null && jobs.length === 0 && <Empty title={noQuests(state === 0 ? null : states[state]!.label, chosen, (id) => names.key(id))} />}
            <div class="list">
                {jobs.map((job) => <JobRow key={job.id} job={job} poolId={poolId} names={names} now={now} tag={orNull(chosen.tag)} />)}
            </div>
            {next !== null && (
                <div class="toolbar">
                    <button type="button" class="button" disabled={pages.data === null} onClick={() => setBefore([...before, next])}>
                        Show older
                    </button>
                </div>
            )}
        </>
    );
}

interface Option {
    value: string;
    label: string;
}

/**
 * A list to narrow the history by one of its quests' values: any (""), or one of `options`. The value chosen stays in the
 * list while the list is loading, or after its last quest has gone.
 */
function ListFilter({ id, label, any, value, options, onChange }: { id: string; label: string; any: string; value: string; options: readonly Option[]; onChange: (value: string) => void }) {
    const listed = value === "" || options.some((option) => option.value === value) ? options : [{ value, label: value }, ...options];
    return (
        <div class="list-filter">
            <label for={id}>{label}</label>
            <select id={id} value={value} onChange={(event) => onChange((event.target as HTMLSelectElement).value)}>
                <option value="">{any}</option>
                {listed.map((option) => (
                    <option key={option.value} value={option.value}>
                        {option.label}
                    </option>
                ))}
            </select>
        </div>
    );
}

function named(values: readonly string[] | undefined): Option[] {
    return (values ?? []).map((value) => ({ value, label: value }));
}

function orNull(value: string): string | null {
    return value === "" ? null : value;
}

/** What an empty history says: that there is no quest yet, or none of those it is narrowed to. */
function noQuests(state: string | null, chosen: Chosen, peonName: (id: string) => string): string {
    if (state === null && Object.values(chosen).every((value) => value === "")) return "No quests yet.";
    const which = [
        state === null ? "" : `${state.toLowerCase()} `,
        chosen.kind === "" ? "" : `${chosen.kind} `,
        "quests",
        chosen.model === "" ? "" : ` with ${chosen.model}`,
        chosen.tag === "" ? "" : ` tagged “${chosen.tag}”`,
        chosen.peon === "" ? "" : ` run by ${peonName(chosen.peon)}`,
    ];
    return `No ${which.join("")}.`;
}
