// The form that adds a model, or a version of one (DESIGN.md, "Adding a model"). It starts from what the person has: the
// model's address on Hugging Face, or its files on this computer. From that it fills in the rest, never over what the
// person typed: the name, from the repository or the file; the licence, from the model card; which files the model is
// made of and what each one is, from what the tAIvern's plugins say of their files (CONTEXT.md, decision 39); and what
// runs it, from what the tAIvern's peons report. What most people never touch waits under More options. A new version
// starts as the current one is, so that only what differs needs changing. Files from this computer are hashed here and
// uploaded to the tAIvern's store unless it holds them already; files from the hub are known by their hashes, and peons
// download them from there.

import type { Model, ModelVersion, PluginRole, WorkerStatus } from "@taiverns/shared";
import type { ComponentChildren } from "preact";
import { useEffect, useMemo, useRef, useState } from "preact/hooks";
import { api } from "../api";
import { bytes } from "../format";
import { hashFile } from "../hashing";
import { useLoad } from "../hooks";
import { fileSha256, fileUrl, type HubFile, type HubModel, hubSource, kindsOfTask, sourcePage } from "../hub";
import { LocalFile, type LocalFileWork } from "../local-file";
import { choosePlugin, fillDraft, guessRoles, kindsFor, mainPath, nameFromFile, nameFromRepo, proposal, roleFor, rowPath } from "../model-guesses";
import { backendChoices, type DraftField, draftFrom, emptyDraft, type FileOrigin, type FileRow, localFiles, originName, type PluginChoice, pluginChoices, type Problem, roleChoices, roleLabel, rowFile, splitList, type VersionDraft, versionRequest, withName } from "../model-versions";
import { href } from "../router";
import { corsRule, sendWithXhr, uploadFile } from "../uploads";
import { kindWords } from "../words";
import { fetcher, HubFiles, HubReader } from "./hub-reader";
import { Chip, Copy, ErrorNote, ProgressBar } from "./ui";

/** A repository read from the hub, with the token that read it, which its small files need to be hashed. */
interface HubRead {
    model: HubModel;
    token: string;
}

/** Where files picked on this computer go: in place of a file on the form, as a role the plugin needs, or beside the others. */
type Target = { replace: FileOrigin } | { role: string } | null;

/** The fields under More options, which open by themselves when one of them has something to fix. */
const moreFields: readonly DraftField[] = ["pluginVersion", "licence", "gpu", "vramGb", "ramGb", "defaults", "source"];

export function VersionForm(props: { poolId: string; base: ModelVersion | null; models: Model[]; workers: WorkerStatus[]; onCancel: () => void; onAdded: (added: { version: ModelVersion; created: boolean }) => Promise<void> }) {
    const { poolId, base, models, workers } = props;
    const [draft, setDraftState] = useState<VersionDraft>(() => (base === null ? emptyDraft() : draftFrom(base)));
    const latest = useRef(draft);
    const setDraft = (next: VersionDraft | ((current: VersionDraft) => VersionDraft)) => {
        latest.current = typeof next === "function" ? next(latest.current) : next;
        setDraftState(latest.current);
    };
    // What the person typed or chose themselves, which the form's guesses leave alone. A new version keeps the one before it.
    const touched = useRef<Set<DraftField>>(new Set(base === null ? [] : ["name", "plugin", "kinds", "licence", "source"]));
    const set = (field: Exclude<DraftField, "files">, value: string) => {
        touched.current.add(field);
        setDraft((current) => ({ ...current, [field]: value }));
    };
    const [reads, setReads] = useState<HubRead[]>([]);
    const [hubOpen, setHubOpen] = useState(false);
    const [choosing, setChoosing] = useState(false);
    const [fetching, setFetching] = useState(0);
    const [fetchFailure, setFetchFailure] = useState<Error | null>(null);
    const [, setTick] = useState(0);
    const [tried, setTried] = useState(false);
    const [phase, setPhase] = useState<"uploading" | "adding" | null>(null);
    const [failure, setFailure] = useState<Error | null>(null);
    const [dropping, setDropping] = useState(false);
    const target = useRef<Target>(null);
    const picker = useRef<HTMLInputElement>(null);
    const store = useLoad(() => api.store(poolId), [poolId]);

    const work = useMemo<LocalFileWork>(
        () => ({
            hash: hashFile,
            holds: (sha256) => api.holdsFile(poolId, sha256),
            upload: (file, sha256, progress, signal) => uploadFile(file, sha256, { ask: (hash, size) => api.askUpload(poolId, hash, size), send: sendWithXhr, complete: api.completeUpload }, progress, signal),
        }),
        [poolId],
    );
    const locals = localFiles(draft);

    // Show the local files' hashing and uploading as it goes, and stop them when the form goes.
    useEffect(() => {
        const unsubscribe = locals.map((local) => local.onChange(() => setTick((tick) => tick + 1)));
        return () => unsubscribe.forEach((off) => off());
    }, [draft.files]);
    useEffect(() => () => localFiles(latest.current).forEach((local) => local.stop()), []);

    const working = phase !== null || locals.some((local) => !local.idle);
    useEffect(() => {
        if (!working) return;
        const warn = (event: BeforeUnloadEvent) => event.preventDefault();
        window.addEventListener("beforeunload", warn);
        return () => window.removeEventListener("beforeunload", warn);
    }, [working]);

    const choices = pluginChoices(workers, models);
    const choiceOf = (plugin: string) => choices.find((choice) => choice.name === plugin.trim()) ?? null;
    const choice = choiceOf(draft.plugin);
    const roles = choice?.roles ?? null;
    const hinted = kindsOfTask(reads[0]?.model.task ?? null);
    const played = (from: VersionDraft) => new Set(from.files.map((row) => row.role.trim()).filter((role) => role !== ""));
    const onForm = (from: VersionDraft, url: string | null) => url !== null && from.files.some((row) => row.origin.from === "hub" && row.origin.file.url === url);
    /** The paths of a repository's files already on the form, whose folders say which of several files of a role to choose. */
    const near = (from: VersionDraft, read: HubRead) => from.files.flatMap((row) => (row.origin.from === "hub" && row.origin.model.repo === read.model.repo ? [row.origin.path] : []));

    /** The plugin, its kinds and each file's role, as the form guesses them, never over what the person chose; `rechoose` lets it choose the plugin again, as when the model's own files arrive. */
    const settle = (next: VersionDraft, paths: readonly string[], rechoose: boolean, kinds: readonly string[]): VersionDraft => {
        let chosen = choiceOf(next.plugin);
        if (!touched.current.has("plugin") && (rechoose || chosen === null)) {
            chosen = choosePlugin(choices, { kinds, paths });
            next = fillDraft(next, touched.current, { plugin: chosen?.name ?? "" });
        }
        next = fillDraft(next, touched.current, { kinds: chosen === null ? "" : kindsFor(chosen, kinds).join(", ") });
        if (chosen?.roles) next = { ...next, files: guessRoles(next.files, chosen.roles) };
        return next;
    };

    /** Adds files of a repository to the form, each as a role, once their hashes are known: the hub's, or, for a small file kept in Git, by downloading it. */
    const addHubFiles = async (read: HubRead, picked: { file: HubFile; role: string }[]) => {
        if (picked.length === 0) return;
        setFetching((count) => count + 1);
        setFetchFailure(null);
        try {
            const rows = await Promise.all(picked.map(async ({ file, role }): Promise<FileRow> => ({ role, origin: { from: "hub", model: read.model, path: file.path, file: { role, sha256: await fileSha256(fetcher, read.model, file, read.token), size: file.size, url: fileUrl(read.model, file.path), path: file.path } } })));
            setDraft((current) => ({ ...current, files: [...current.files, ...rows.filter((row) => row.origin.from === "hub" && !onForm(current, row.origin.file.url))] }));
        } catch (error) {
            setFetchFailure(error instanceof Error ? error : new Error(String(error)));
        } finally {
            setFetching((count) => count - 1);
        }
    };

    /** Adds, of a repository's files, the one file each role of the plugin recognises, for roles no file plays yet; a role that recognises several waits for the person to pick. */
    const propose = (read: HubRead, from: VersionDraft) => {
        const known = choiceOf(from.plugin)?.roles;
        if (known === null || known === undefined) return;
        void addHubFiles(read, proposal(read.model.files, known, played(from), near(from, read)).chosen.map(({ role, file }) => ({ file, role: role.role })));
    };

    const onRead = (model: HubModel, token: string) => {
        const read = { model, token };
        const main = latest.current.files.length === 0;
        const kinds = main ? kindsOfTask(model.task) : hinted;
        setReads((current) => (main ? [read] : [...current.filter((other) => other.model.repo !== model.repo || other.model.commit !== model.commit), read]));
        let next = latest.current;
        if (main) next = fillDraft(next, touched.current, { name: nameFromRepo(model.repo), licence: model.licence ?? "", source: hubSource(model) });
        next = settle(next, model.files.map((file) => file.path), main, kinds);
        setDraft(next);
        setHubOpen(false);
        propose(read, next);
    };

    const pick = (aim: Target) => {
        target.current = aim;
        picker.current?.click();
    };
    const addLocal = (files: File[]) => {
        if (files.length === 0) return;
        const aim = target.current;
        target.current = null;
        const current = latest.current;
        const main = current.files.length === 0;
        let rows = current.files;
        let added = files.map((file): FileRow => {
            const local = new LocalFile(file, work);
            void local.prepare();
            return { role: "", origin: { from: "disk", local } };
        });
        const old = aim !== null && "replace" in aim ? rows.find((row) => row.origin === aim.replace) : undefined;
        if (old !== undefined) {
            if (old.origin.from === "disk") old.origin.local.stop();
            const [first, ...more] = added;
            // The file in its place keeps the name the version gave it, or one typed for it, where the others may look for it.
            const kept = old.path ?? (old.origin.from === "version" ? old.origin.file.path : null);
            rows = rows.map((row) => (row === old ? { role: row.role, origin: first!.origin, ...(kept === null ? {} : { path: kept }) } : row));
            added = more;
        } else if (aim !== null && "role" in aim) {
            added = added.map((row, index) => (index === 0 ? { ...row, role: aim.role } : row));
        }
        let next = settle({ ...current, files: [...rows, ...added] }, [...rows, ...added].flatMap((row) => rowPath(row) ?? []), main, hinted);
        if (main) next = fillDraft(next, touched.current, { name: nameFromFile(mainPath(next.files, choiceOf(next.plugin)?.roles ?? null) ?? "") });
        setDraft(next);
    };
    const choose = (picked: PluginChoice) => {
        touched.current.add("plugin");
        let next = fillDraft({ ...latest.current, plugin: picked.name }, touched.current, { kinds: kindsFor(picked, hinted).join(", ") });
        if (picked.roles !== null) next = { ...next, files: guessRoles(next.files, picked.roles) };
        setDraft(next);
        setChoosing(false);
        for (const read of reads) propose(read, next);
    };
    const toggleKind = (kind: string, on: boolean) => {
        const now = splitList(latest.current.kinds).filter((other) => other !== kind);
        set("kinds", (on ? [...now, kind] : now).join(", "));
    };
    const remove = (row: FileRow) => {
        if (row.origin.from === "disk") row.origin.local.stop();
        setDraft((current) => ({ ...current, files: current.files.filter((other) => other !== row) }));
    };
    const setRole = (row: FileRow, role: string) => setDraft((current) => ({ ...current, files: current.files.map((other) => (other === row ? { ...other, role } : other)) }));
    const setName = (row: FileRow, typed: string) => setDraft((current) => ({ ...current, files: current.files.map((other) => (other === row ? withName(other, typed) : other)) }));

    const result = versionRequest(draft, roles);
    const started = base !== null || draft.files.length > 0 || reads.length > 0;
    const undecided = draft.plugin.trim() === "";
    // Checked as they go: what is wrong shows at once, but not that something is still to do while the form is asking for it.
    const shown = !started ? [] : result.problems.filter((problem) => !problem.pending && (tried || !((undecided && (problem.field === "plugin" || problem.field === "kinds")) || (problem.field === "files" && problem.row === null && problem.missing === null))));
    const problemOf = (field: DraftField) => shown.find((problem) => problem.field === field && problem.row === null && problem.missing === null) ?? null;
    const name = base?.name ?? draft.name.trim();
    const existing = base === null ? models.find((model) => model.name === name) : undefined;
    const hashing = locals.filter((local) => local.sha256 === null && local.error === null && local.stage !== "stopped");
    const toSend = locals.filter((local) => local.held !== true);
    const sendBytes = toSend.reduce((sum, local) => sum + local.size, 0);
    const sentBytes = toSend.reduce((sum, local) => sum + (local.uploaded ? local.size : (local.sentBytes ?? 0)), 0);
    const advanced = shown.some((problem) => moreFields.includes(problem.field) || (problem.field === "plugin" && touched.current.has("plugin")));
    const busy = phase !== null;

    // Of the repositories read, the files a role no file plays yet recognises: to pick one where there are several, or to add an optional one.
    const offers =
        roles === null || fetching > 0
            ? []
            : reads.flatMap((read) => {
                  const offered = proposal(read.model.files, roles, played(draft), near(draft, read));
                  return [...offered.choices.map((found) => ({ read, ...found })), ...offered.chosen.map(({ role, file }) => ({ read, role, files: [file] }))];
              })
              // What the model can't do without comes first; what it may do without, after.
              .sort((a, b) => Number(b.role.required) - Number(a.role.required));
    // Why several files could play one role is said once, on the first offer where it shows.
    const explained = offers.find((offer) => offer.files.length > 1) ?? null;
    const missing = shown.filter((problem) => problem.missing !== null && !offers.some((offer) => offer.role === problem.missing));

    const submit = async () => {
        setTried(true);
        setFailure(null);
        if (result.request === null) return;
        const request = result.request;
        try {
            setPhase("uploading");
            for (const local of locals) await local.upload();
            setPhase("adding");
            const added = await api.addModelVersion(poolId, name, request);
            setPhase(null);
            await props.onAdded(added);
        } catch (error) {
            setPhase(null);
            setFailure(error instanceof Error ? error : new Error(String(error)));
        }
    };

    const label = phase === "uploading" ? `Uploading… ${sendBytes === 0 ? 100 : Math.floor((sentBytes / sendBytes) * 100)}%` : phase === "adding" ? "Adding…" : hashing.length > 0 ? `Reading ${hashing.length === 1 ? "a file" : `${hashing.length} files`}…` : base === null ? "Add the model" : "Add the version";

    return (
        <form
            class={dropping ? "card form form-wide version-form dropping" : "card form form-wide version-form"}
            onSubmit={(event) => {
                event.preventDefault();
                if (phase === null) void submit();
            }}
            onDragOver={(event) => {
                if (busy || !event.dataTransfer?.types.includes("Files")) return;
                event.preventDefault();
                setDropping(true);
            }}
            onDragLeave={(event) => {
                if (event.currentTarget === event.target) setDropping(false);
            }}
            onDrop={(event) => {
                if (busy || !event.dataTransfer?.types.includes("Files")) return;
                event.preventDefault();
                setDropping(false);
                target.current = null;
                addLocal([...(event.dataTransfer?.files ?? [])]);
            }}
        >
            <h2>
                {base === null ? (
                    "Add a model"
                ) : (
                    <>
                        A new version of <span class="model">{base.name}</span>
                    </>
                )}
            </h2>
            <p class="muted small">
                {base === null
                    ? "Paste where the model is on Hugging Face, or pick its files on this computer. The form fills in the rest from them, and you check it before it is added."
                    : `It starts as version ${base.version} is: change what differs. Once added, ${base.name} points at it; version ${base.version} stays, and the name can be pointed back at it.`}
            </p>

            {!started && (
                <div class="model-source">
                    <HubReader id="model-hub" label="Where is it on Hugging Face?" onRead={onRead} autoFocus />
                    <p class="model-source-or muted small">or</p>
                    <div class="file-adders">
                        <button type="button" class="button" onClick={() => pick(null)}>
                            Choose its files on this computer
                        </button>
                        <span class="muted small">or drop them here</span>
                    </div>
                </div>
            )}

            {started && (
                <fieldset class="model-files-field">
                    <legend>Its files</legend>
                    {reads.map((read) => (
                        <HubSummary key={`${read.model.repo}@${read.model.commit}`} model={read.model} />
                    ))}
                    {draft.files.length > 0 && (
                        <div class="file-rows">
                            {draft.files.map((row) => (
                                <FileRowView key={row.origin} row={row} roles={roles} problems={shown.filter((problem) => problem.row === row)} busy={busy} onRole={(role) => setRole(row, role)} onName={(typed) => setName(row, typed)} onReplace={() => pick({ replace: row.origin })} onRemove={() => remove(row)} />
                            ))}
                        </div>
                    )}
                    {fetching > 0 && <p class="muted small">Getting the files' hashes from Hugging Face…</p>}
                    <ErrorNote error={fetchFailure} />
                    {offers.map((offer) => (
                        <RoleOffer
                            key={`${offer.read.model.repo} ${offer.role.role}`}
                            role={offer.role}
                            files={offer.files}
                            explain={offer === explained}
                            busy={busy}
                            onUse={async (file) => {
                                await addHubFiles(offer.read, [{ file, role: offer.role.role }]);
                                // The file's folder may settle which of several files the other roles take.
                                propose(offer.read, latest.current);
                            }}
                        />
                    ))}
                    {missing.map((problem) => (
                        <div key={problem.missing!.role} class="missing-role">
                            <p class="field-problem small">{problem.message}</p>
                            <div class="file-adders">
                                <button type="button" class="button button-small" disabled={busy} onClick={() => setHubOpen(true)}>
                                    From Hugging Face
                                </button>
                                <button type="button" class="button button-small" disabled={busy} onClick={() => pick({ role: problem.missing!.role })}>
                                    From this computer
                                </button>
                            </div>
                        </div>
                    ))}
                    {undecided && reads.length > 0 && draft.files.length === 0 && <p class="muted small">Once you say below what it does, the form picks the files it needs.</p>}
                    <div class="file-adders">
                        <span class="muted small">{draft.files.length === 0 ? "Add its files:" : "Add another file:"}</span>
                        <button type="button" class="button button-small" disabled={busy} onClick={() => setHubOpen(!hubOpen)} aria-expanded={hubOpen}>
                            From Hugging Face
                        </button>
                        <button type="button" class="button button-small" disabled={busy} onClick={() => pick(null)}>
                            From this computer
                        </button>
                        <span class="muted small">or drop them here</span>
                    </div>
                    {hubOpen && (
                        <div class="card hub-picker">
                            <HubReader id="model-hub-more" label="Its address on Hugging Face" onRead={onRead} autoFocus />
                            <div class="form-actions">
                                <button type="button" class="button button-small" onClick={() => setHubOpen(false)}>
                                    Close
                                </button>
                            </div>
                        </div>
                    )}
                    {store.data?.kind === "s3" && locals.length > 0 && <CorsNote bucket={store.data.bucket} endpoint={store.data.endpoint} />}
                    {reads.map((read) => (
                        <HubFiles
                            key={`${read.model.repo}@${read.model.commit}`}
                            model={read.model}
                            open={choice !== null && fetching === 0 && !draft.files.some((row) => row.origin.from === "hub" && row.origin.model === read.model) && !offers.some((offer) => offer.read === read)}
                            onForm={(url) => onForm(draft, url)}
                            onAdd={(file) => addHubFiles(read, [{ file, role: roles === null ? "" : (roleFor(file.path, roles)?.role ?? "") }])}
                        />
                    ))}
                    <Note problem={problemOf("files")}>{draft.files.length === 0 ? null : `${draft.files.length === 1 ? "1 file" : `${draft.files.length} files`}, ${bytes(draft.files.reduce((sum, row) => sum + rowFile(row).size, 0))} in all.`}</Note>
                </fieldset>
            )}

            {started && (
                <fieldset class="model-files-field model-runs">
                    <legend>What it does</legend>
                    {choices.length === 0 && undecided ? (
                        <p class="callout callout-warning small">
                            No peon has joined this tAIvern yet, so nothing says what can run this model. <a href={href({ page: "pool", poolId, tab: "workers" })}>Invite one on the Peons tab</a>, then come back to add it. If you know which plugin runs it, name it under More options.
                        </p>
                    ) : undecided || choosing ? (
                        <PluginChooser choices={choices} current={choice} onChoose={choose} />
                    ) : (
                        <>
                            <p class="small runs-on">
                                {choice === null ? (
                                    <>
                                        No peon of this tAIvern has said it runs <strong>{draft.plugin.trim()}</strong>: its quests wait until one does.
                                    </>
                                ) : (
                                    <>
                                        Peons run it with <strong>{choice.name}</strong>
                                        {choice.peons.length === 0 ? ", which none of this tAIvern's peons has said it runs yet." : `: ${choice.peons.length === 1 ? "1 peon" : `${choice.peons.length} peons`} of this tAIvern ${choice.peons.length === 1 ? "has" : "have"} it.`}
                                    </>
                                )}{" "}
                                {choices.length > 1 && (
                                    <button type="button" class="link-button" disabled={busy} onClick={() => setChoosing(true)}>
                                        Change
                                    </button>
                                )}
                            </p>
                            <KindChecks offered={[...new Set([...(choice?.kinds ?? []), ...splitList(draft.kinds)])]} chosen={splitList(draft.kinds)} onToggle={toggleKind} />
                        </>
                    )}
                    <Note problem={problemOf("plugin") ?? problemOf("kinds")}>{null}</Note>
                </fieldset>
            )}

            {started && base === null && (
                <>
                    <label for="model-name">Name</label>
                    <input id="model-name" type="text" autoComplete="off" spellcheck={false} value={draft.name} placeholder="my-image-model" onInput={(event) => set("name", (event.target as HTMLInputElement).value)} />
                    <Note problem={problemOf("name")}>{existing !== undefined ? `There is a model ${existing.name} already: this adds a new version of it.` : "Quests ask for the model by this name."}</Note>
                </>
            )}

            {started && (
                <p class="small licence-line">
                    <span class="muted">Licence:</span> {draft.licence.trim() === "" ? <span class="muted">not given</span> : draft.licence.trim()}
                    {draft.licence.trim() !== "" && reads[0]?.model.licence === draft.licence.trim() && <span class="muted">, from its model card</span>}
                    <span class="muted">. To change it, see More options.</span>
                </p>
            )}

            {started && (
                <details class="more" open={advanced || undefined}>
                    <summary>More options</summary>
                    <div class="details-fields">
                        <p class="muted small field-note">Most models need none of these.</p>
                        {draft.files.length > 0 && (
                            <>
                                <span class="field-label">Each file's role, its name, and its hash</span>
                                <p class="muted small field-note">A peon puts the model's files in one folder, each under its name, where files that look for each other by name, such as a network and its weights, find each other. A file keeps its own name unless another is typed: its path in the repository, or its name on this computer.</p>
                                <div class="file-rows">
                                    {draft.files.map((row) => (
                                        <div key={row.origin} class="file-row file-row-detail">
                                            <input class="file-role" type="text" autoComplete="off" spellcheck={false} list="model-roles" aria-label={`The role of ${fileName(row)}`} value={row.role} placeholder="Its role" disabled={busy} onInput={(event) => setRole(row, (event.target as HTMLInputElement).value)} />
                                            <div class="file-row-main">
                                                <NameInput row={row} busy={busy} onName={(typed) => setName(row, typed)} />
                                                <code class="muted small hash">{rowFile(row).sha256 ?? "not read yet"}</code>
                                            </div>
                                        </div>
                                    ))}
                                </div>
                                <datalist id="model-roles">
                                    {[...new Set([...(roles ?? []).map((role) => role.role), ...roleChoices(models)])].map((role) => (
                                        <option key={role} value={role} />
                                    ))}
                                </datalist>
                            </>
                        )}

                        <label for="model-plugin">Plugin</label>
                        <input id="model-plugin" type="text" autoComplete="off" spellcheck={false} list="model-plugins" value={draft.plugin} placeholder="stable-diffusion-cpp" onInput={(event) => set("plugin", (event.target as HTMLInputElement).value)} />
                        <datalist id="model-plugins">
                            {choices.map((known) => (
                                <option key={known.name} value={known.name} />
                            ))}
                        </datalist>
                        <p class="muted small field-note">The part of the peon that runs it. Choosing what it does, above, sets it.</p>

                        <label for="model-plugin-version">
                            Plugin version, at least <span class="muted">(optional)</span>
                        </label>
                        <input id="model-plugin-version" type="text" autoComplete="off" spellcheck={false} list="model-plugin-versions" value={draft.pluginVersion} placeholder={choice?.versions[0] ?? "1.2.0"} onInput={(event) => set("pluginVersion", (event.target as HTMLInputElement).value)} />
                        <datalist id="model-plugin-versions">
                            {choice?.versions.map((version) => (
                                <option key={version} value={version} />
                            ))}
                        </datalist>
                        <Note problem={problemOf("pluginVersion")}>Peons take its quests only with this version of the plugin, or a newer one. Empty for any version.</Note>

                        <label for="model-kinds">Kinds of quest</label>
                        <input id="model-kinds" type="text" autoComplete="off" spellcheck={false} value={draft.kinds} placeholder="image.generate, image.edit" onInput={(event) => set("kinds", (event.target as HTMLInputElement).value)} />
                        <p class="muted small field-note">The kinds, as quest givers name them, with commas between.</p>

                        <label for="model-licence">
                            Licence <span class="muted">(optional)</span>
                        </label>
                        <input id="model-licence" type="text" autoComplete="off" value={draft.licence} placeholder="apache-2.0, or the licence's name" onInput={(event) => set("licence", (event.target as HTMLInputElement).value)} />
                        <Note problem={problemOf("licence")}>Once others run peons, each takes only the licences its owner accepts.</Note>

                        <label for="model-gpu">
                            GPU backends <span class="muted">(optional)</span>
                        </label>
                        <input id="model-gpu" type="text" autoComplete="off" spellcheck={false} value={draft.gpu} placeholder="cuda, vulkan" onInput={(event) => set("gpu", (event.target as HTMLInputElement).value)} />
                        <Suggestions items={backendChoices(workers).filter((backend) => !splitList(draft.gpu).includes(backend))} onPick={(backend) => set("gpu", [...splitList(draft.gpu), backend].join(", "))} />
                        <Note problem={problemOf("gpu")}>Only peons with a GPU of one of these take its quests. Empty for a model that runs without a GPU, or on any.</Note>
                        <div class="field-pair">
                            <div>
                                <label for="model-vram">
                                    VRAM, GB <span class="muted">(optional)</span>
                                </label>
                                <input id="model-vram" type="text" inputMode="decimal" autoComplete="off" value={draft.vramGb} placeholder="8" onInput={(event) => set("vramGb", (event.target as HTMLInputElement).value)} />
                                <Note problem={problemOf("vramGb")}>On one GPU.</Note>
                            </div>
                            <div>
                                <label for="model-ram">
                                    RAM, GB <span class="muted">(optional)</span>
                                </label>
                                <input id="model-ram" type="text" inputMode="decimal" autoComplete="off" value={draft.ramGb} placeholder="16" onInput={(event) => set("ramGb", (event.target as HTMLInputElement).value)} />
                                <Note problem={problemOf("ramGb")}>On the machine.</Note>
                            </div>
                        </div>
                        <label for="model-defaults">
                            The plugin's defaults <span class="muted">(optional, JSON)</span>
                        </label>
                        <textarea id="model-defaults" rows={4} spellcheck={false} value={draft.defaults} placeholder={'{ "steps": 30 }'} onInput={(event) => set("defaults", (event.target as HTMLTextAreaElement).value)} />
                        <Note problem={problemOf("defaults")}>Settings the plugin gets with each quest, under the quest's own.</Note>
                        <label for="model-source">
                            Source <span class="muted">(optional)</span>
                        </label>
                        <input id="model-source" type="text" autoComplete="off" spellcheck={false} value={draft.source} placeholder="Where it came from" onInput={(event) => set("source", (event.target as HTMLInputElement).value)} />
                        <Note problem={problemOf("source")}>A model from Hugging Face fills it in.</Note>
                    </div>
                </details>
            )}

            <input
                ref={picker}
                type="file"
                multiple
                hidden
                onChange={(event) => {
                    const input = event.target as HTMLInputElement;
                    addLocal([...(input.files ?? [])]);
                    input.value = "";
                }}
            />

            {phase === "uploading" && sendBytes > 0 && (
                <div class="upload-progress">
                    <ProgressBar step={sentBytes} steps={sendBytes} label="Upload" />
                    <span class="muted small">
                        {bytes(sentBytes)} of {bytes(sendBytes)} sent to this tAIvern's store
                    </span>
                </div>
            )}
            <ErrorNote error={failure} />
            {tried && shown.length > 0 && <p class="error-note">{shown.length === 1 ? "One thing needs fixing first: see above." : `${shown.length} things need fixing first: see above.`}</p>}
            <div class="form-actions">
                {started && (
                    <button type="submit" class="button button-primary" disabled={busy || hashing.length > 0 || fetching > 0}>
                        {label}
                    </button>
                )}
                <button type="button" class="button" disabled={phase === "adding"} onClick={props.onCancel}>
                    Cancel
                </button>
            </div>
        </form>
    );
}

/** A hint under a field, or what is wrong with it. */
function Note({ problem, children }: { problem: Problem | null; children: ComponentChildren }) {
    if (problem !== null) return <p class="field-problem small">{problem.message}</p>;
    return children === null ? null : <p class="muted small field-note">{children}</p>;
}

/** Values the form knows of, to add with a click. */
function Suggestions({ items, onPick }: { items: string[]; onPick: (item: string) => void }) {
    if (items.length === 0) return null;
    return (
        <div class="suggestions">
            {items.map((item) => (
                <button key={item} type="button" class="suggestion" onClick={() => onPick(item)} title={`Add ${item}`}>
                    + {item}
                </button>
            ))}
        </div>
    );
}

/** A repository read: which, at which commit, and whether peons need a token for it. */
function HubSummary({ model }: { model: HubModel }) {
    const page = sourcePage(hubSource(model));
    return (
        <div class="hub-model small">
            From{" "}
            <a href={page ?? undefined} target="_blank" rel="noreferrer">
                {model.repo}
            </a>
            {model.folder !== undefined && <>, its folder {model.folder}</>}
            {model.revision !== "main" && <> at {model.revision}</>}
            {model.gated && <p class="callout callout-warning small">Hugging Face asks people to accept its terms before they download this model: peons need a Hugging Face token that can read it, in HF_TOKEN.</p>}
        </div>
    );
}

/** What runs the model, as a choice among what the tAIvern's peons run, each said by the quests it takes. */
function PluginChooser({ choices, current, onChoose }: { choices: PluginChoice[]; current: PluginChoice | null; onChoose: (choice: PluginChoice) => void }) {
    return (
        <fieldset class="choices">
            <legend>What will quests do with it?</legend>
            {choices.map((choice) => (
                <label key={choice.name} class={choice === current ? "choice choice-current" : "choice"}>
                    <input type="radio" name="model-plugin-choice" checked={choice === current} onChange={() => onChoose(choice)} />
                    <span class="choice-label">{choice.kinds.length === 0 ? choice.name : choice.kinds.map((kind) => kindWords[kind] ?? kind).join("; ")}</span>
                    <span class="muted small">
                        With {choice.name}
                        {choice.peons.length === 0 ? ", which this tAIvern's models name but none of its peons has said it runs" : `, which ${choice.peons.length === 1 ? "1 peon" : `${choice.peons.length} peons`} of this tAIvern ${choice.peons.length === 1 ? "has" : "have"}`}
                    </span>
                </label>
            ))}
        </fieldset>
    );
}

/** The kinds of quest the model takes, among those its plugin runs, in plain words with the kind beside. */
function KindChecks({ offered, chosen, onToggle }: { offered: string[]; chosen: string[]; onToggle: (kind: string, on: boolean) => void }) {
    if (offered.length === 0) return null;
    if (offered.length === 1 && chosen.includes(offered[0]!)) {
        const kind = offered[0]!;
        return (
            <p class="small kind-line">
                <span class="muted">Quests it takes:</span> {kindWords[kind] ?? kind} <code class="muted small">{kind}</code>
            </p>
        );
    }
    return (
        <div class="kind-checks" role="group" aria-label="Quests it takes">
            <span class="muted small">Quests it takes:</span>
            {offered.map((kind) => (
                <label key={kind} class="check">
                    <input type="checkbox" checked={chosen.includes(kind)} onChange={(event) => onToggle(kind, (event.target as HTMLInputElement).checked)} />
                    <span>
                        {kindWords[kind] ?? kind} <code class="muted small">{kind}</code>
                    </span>
                </label>
            ))}
        </div>
    );
}

/** The files of a repository that a role no file plays yet recognises: one to add, or several to pick one of. */
function RoleOffer({ role, files, explain, busy, onUse }: { role: PluginRole; files: HubFile[]; explain: boolean; busy: boolean; onUse: (file: HubFile) => Promise<void> }) {
    const [using, setUsing] = useState<HubFile | null>(null);
    const use = async (file: HubFile) => {
        setUsing(file);
        try {
            await onUse(file);
        } finally {
            setUsing(null);
        }
    };
    const what = role.about.replace(/\.$/, "");
    return (
        <div class={role.required ? "role-offer" : "role-offer role-offer-optional"}>
            <p class="small">
                <strong>{what}</strong> <code class="muted small">{role.role}</code>
                {role.required ? (files.length > 1 ? `: ${files.length} files in the repository could be it. Pick one.` : ": this file is it.") : files.length > 1 ? `, if you want it: ${files.length} files could be it. Pick one.` : ", if you want it."}
            </p>
            {explain && <p class="muted small field-note">These are often the same model at different sizes. A smaller file downloads sooner and needs less memory; a bigger one usually gives better results.</p>}
            <ul class="hub-files">
                {files.map((file) => (
                    <li key={file.path}>
                        <span class="hub-file-path">{file.path}</span>
                        <span class="muted small">{bytes(file.size)}</span>
                        <button type="button" class="button button-small" disabled={busy || using !== null} onClick={() => void use(file)}>
                            {using === file ? "Adding…" : role.required ? "Use this" : "Add"}
                        </button>
                    </li>
                ))}
            </ul>
        </div>
    );
}

function fileName(row: FileRow): string {
    const origin = row.origin;
    return origin.from === "disk" ? origin.local.name : origin.from === "hub" ? origin.path : (origin.file.path ?? `As in version ${origin.version}`);
}

/** A file's name in the model's folder: its own, shown as the placeholder, until another is typed. */
function NameInput({ row, busy, onName }: { row: FileRow; busy: boolean; onName: (typed: string) => void }) {
    return <input class="file-name-input" type="text" autoComplete="off" spellcheck={false} aria-label={`The name of ${fileName(row)} in the model's folder`} value={row.path ?? ""} placeholder={originName(row.origin) ?? "Its name, such as model.safetensors"} disabled={busy} onInput={(event) => onName((event.target as HTMLInputElement).value)} />;
}

function FileRowView({ row, roles, problems, busy, onRole, onName, onReplace, onRemove }: { row: FileRow; roles: PluginRole[] | null; problems: Problem[]; busy: boolean; onRole: (role: string) => void; onName: (typed: string) => void; onReplace: () => void; onRemove: () => void }) {
    const origin = row.origin;
    const role = row.role.trim();
    // The role is shown in words, and asked for only where it needs saying: none guessed, one the plugin doesn't describe, a file with something to fix, or a plugin that describes no files.
    const ask = role === "" || roles === null || !roles.some((known) => known.role === role) || problems.some((problem) => !problem.pending && !problem.name);
    // Its name is asked for where it needs fixing; else it waits under More options.
    const askName = problems.some((problem) => problem.name);
    return (
        <div class="file-row">
            <div class="file-row-role">{role === "" ? <span class="muted">What is this file?</span> : <span class="file-role-label">{roleLabel(role, roles)}</span>}</div>
            <div class="file-row-main">
                {origin.from === "disk" ? <LocalFileView local={origin.local} /> : <RemoteFileView origin={origin} />}
                {problems.map((problem) => (
                    <p key={problem.message} class="field-problem small">
                        {problem.message}
                    </p>
                ))}
                {ask && <RoleInput row={row} roles={roles} busy={busy} onRole={onRole} />}
                {askName && <NameInput row={row} busy={busy} onName={onName} />}
            </div>
            <div class="file-row-actions">
                {origin.from === "disk" && origin.local.stage === "failed" && !busy && (
                    <button type="button" class="button button-small" onClick={() => void (origin.local.sha256 === null ? origin.local.prepare() : origin.local.upload().catch(() => {}))}>
                        Try again
                    </button>
                )}
                {origin.from !== "hub" && (
                    <button type="button" class="button button-small" disabled={busy} onClick={onReplace} title="Put a file from this computer in its place, as the same role">
                        Replace
                    </button>
                )}
                <button type="button" class="button button-small button-danger" disabled={busy} onClick={onRemove} aria-label={`Take ${fileName(row)} off`}>
                    Remove
                </button>
            </div>
        </div>
    );
}

/** What a file is: a choice among the roles its plugin describes, or typed where the plugin describes none. */
function RoleInput({ row, roles, busy, onRole }: { row: FileRow; roles: PluginRole[] | null; busy: boolean; onRole: (role: string) => void }) {
    const role = row.role.trim();
    if (roles === null)
        return <input class="file-role" type="text" autoComplete="off" spellcheck={false} list="model-roles" aria-label={`What ${fileName(row)} is`} value={row.role} placeholder="Its role, such as diffusion" disabled={busy} onInput={(event) => onRole((event.target as HTMLInputElement).value)} />;
    return (
        <select class="file-role" aria-label={`What ${fileName(row)} is`} value={role} disabled={busy} onChange={(event) => onRole((event.target as HTMLSelectElement).value)}>
            <option value="">Choose what it is…</option>
            {roles.map((known) => (
                <option key={known.role} value={known.role}>
                    {roleLabel(known.role, roles)}
                </option>
            ))}
            {role !== "" && !roles.some((known) => known.role === role) && <option value={role}>{role}</option>}
        </select>
    );
}

/** A file from this computer: its name and size, and how far it is from read to uploaded. */
function LocalFileView({ local }: { local: LocalFile }) {
    const stage = local.stage;
    return (
        <>
            <div class="file-row-title">
                <span class="file-name">{local.name}</span>
                <span class="muted small">{bytes(local.size)}</span>
                {stage === "held" && <Chip tone="good">Already in this tAIvern</Chip>}
                {stage === "toUpload" && <Chip tone="waiting">Goes up to this tAIvern's store</Chip>}
                {stage === "uploaded" && <Chip tone="good">Uploaded</Chip>}
                {stage === "checking" && <Chip tone="quiet">Checking the tAIvern…</Chip>}
            </div>
            {stage === "hashing" && (
                <div class="file-row-progress">
                    <ProgressBar step={local.hashedBytes} steps={local.size} label={`Reading ${local.name}`} />
                    <span class="muted small">Reading it: {bytes(local.hashedBytes)} of {bytes(local.size)}</span>
                </div>
            )}
            {stage === "uploading" && (
                <div class="file-row-progress">
                    <ProgressBar step={local.sentBytes ?? 0} steps={local.size} label={`Uploading ${local.name}`} />
                    <span class="muted small">Uploading: {bytes(local.sentBytes ?? 0)} of {bytes(local.size)}</span>
                </div>
            )}
            {stage === "failed" && local.error !== null && <p class="field-problem small">{local.error.message}</p>}
        </>
    );
}

/** A file kept from an earlier version, or from the hub: where peons fetch it. */
function RemoteFileView({ origin }: { origin: Exclude<FileOrigin, { from: "disk" }> }) {
    const file = origin.file;
    return (
        <div class="file-row-title">
            <span class="file-name">{origin.from === "hub" ? origin.path : (file.path ?? `As in version ${origin.version}`)}</span>
            <span class="muted small">{bytes(file.size)}</span>
            <span class="muted small">{origin.from === "hub" ? `from ${origin.model.repo}` : file.url === null ? "in this tAIvern's store" : `from ${hostOf(file.url)}`}</span>
        </div>
    );
}

function hostOf(url: string): string {
    try {
        return new URL(url).host;
    } catch {
        return "its URL";
    }
}

/** Files from this computer go straight to a connected bucket, which takes them only if its CORS rules let this site send them. */
function CorsNote({ bucket, endpoint }: { bucket: string; endpoint: string }) {
    const rule = JSON.stringify(corsRule(window.location.origin), null, 2);
    const r2 = /\.r2\.cloudflarestorage\.com$/.test(new URL(endpoint).hostname);
    return (
        <details class="help cors-note">
            <summary>Files from this computer go straight to the bucket {bucket}</summary>
            <p>
                A bucket takes files from a web page only if its CORS rules let that page's site send them. If the upload fails at once, add this rule
                {r2 ? ", in Cloudflare: R2, the bucket, Settings, CORS policy." : " in the store's settings for the bucket."}
            </p>
            <pre class="command">{rule}</pre>
            <Copy text={rule} label="Copy the rule" />
        </details>
    );
}
