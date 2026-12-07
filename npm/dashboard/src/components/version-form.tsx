// The form that adds a model, or a version of one (DESIGN.md, "Adding a model"). A new version starts as the current one
// is, so that only what differs needs changing: a file replaced, a plugin version raised. Files come from this computer,
// hashed here and uploaded to the tAIvern's store unless it holds them already, or from the Hugging Face hub, by hash.

import type { Model, ModelVersion, Sha256, WorkerStatus } from "@taiverns/shared";
import type { ComponentChildren } from "preact";
import { useEffect, useMemo, useRef, useState } from "preact/hooks";
import { api } from "../api";
import { bytes, shortId } from "../format";
import { hashFile } from "../hashing";
import { useLoad } from "../hooks";
import { fileUrl, type HubFile, type HubModel, hubSource } from "../hub";
import { LocalFile, type LocalFileWork } from "../local-file";
import { backendChoices, type DraftField, draftFrom, emptyDraft, type FileOrigin, type FileRow, localFiles, pluginChoices, type Problem, roleChoices, splitList, type VersionDraft, versionRequest } from "../model-versions";
import { corsRule, sendWithXhr, uploadFile } from "../uploads";
import { HubPicker } from "./hub-picker";
import { Chip, Copy, ErrorNote, ProgressBar } from "./ui";

export function VersionForm(props: { poolId: string; base: ModelVersion | null; models: Model[]; workers: WorkerStatus[]; onCancel: () => void; onAdded: (added: { version: ModelVersion; created: boolean }) => Promise<void> }) {
    const { poolId, base, models, workers } = props;
    const [draft, setDraft] = useState<VersionDraft>(() => (base === null ? emptyDraft() : draftFrom(base)));
    const set = (change: Partial<VersionDraft>) => setDraft((current) => ({ ...current, ...change }));
    const [, setTick] = useState(0);
    const [tried, setTried] = useState(false);
    const [phase, setPhase] = useState<"uploading" | "adding" | null>(null);
    const [failure, setFailure] = useState<Error | null>(null);
    const [hubOpen, setHubOpen] = useState(false);
    const [dropping, setDropping] = useState(false);
    const replacing = useRef<FileOrigin | null>(null);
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
    const latest = useRef(draft);
    latest.current = draft;
    useEffect(() => () => localFiles(latest.current).forEach((local) => local.stop()), []);

    const working = phase !== null || locals.some((local) => !local.idle);
    useEffect(() => {
        if (!working) return;
        const warn = (event: BeforeUnloadEvent) => event.preventDefault();
        window.addEventListener("beforeunload", warn);
        return () => window.removeEventListener("beforeunload", warn);
    }, [working]);

    const pick = (origin: FileOrigin | null) => {
        replacing.current = origin;
        picker.current?.click();
    };
    const addLocal = (files: File[]) => {
        if (files.length === 0) return;
        const picked = files.map((file) => {
            const local = new LocalFile(file, work);
            void local.prepare();
            return { from: "disk", local } as const;
        });
        const replaced = replacing.current;
        replacing.current = null;
        setDraft((current) => {
            const old = replaced === null ? undefined : current.files.find((row) => row.origin === replaced);
            if (old === undefined) return { ...current, files: [...current.files, ...picked.map((origin) => ({ role: "", origin }))] };
            if (old.origin.from === "disk") old.origin.local.stop();
            const [first, ...more] = picked;
            return { ...current, files: [...current.files.map((row) => (row === old ? { role: row.role, origin: first! } : row)), ...more.map((origin) => ({ role: "", origin }))] };
        });
    };
    const addFromHub = (model: HubModel, file: HubFile, sha256: Sha256) => {
        const origin: FileOrigin = { from: "hub", model, path: file.path, file: { role: "", sha256, size: file.size, url: fileUrl(model, file.path) } };
        setDraft((current) => ({
            ...current,
            files: [...current.files, { role: "", origin }],
            licence: current.licence.trim() === "" && model.licence !== null ? model.licence : current.licence,
            source: current.source.trim() === "" || current.source.startsWith("huggingface:") ? hubSource(model) : current.source,
        }));
    };
    const remove = (row: FileRow) => {
        if (row.origin.from === "disk") row.origin.local.stop();
        setDraft((current) => ({ ...current, files: current.files.filter((other) => other !== row) }));
    };
    const setRole = (row: FileRow, role: string) => setDraft((current) => ({ ...current, files: current.files.map((other) => (other === row ? { ...other, role } : other)) }));

    const result = versionRequest(draft);
    const shown = tried ? result.problems.filter((problem) => !problem.pending) : [];
    const problemOf = (field: DraftField) => shown.find((problem) => problem.field === field && problem.row === null) ?? null;
    const name = base?.name ?? draft.name.trim();
    const existing = base === null ? models.find((model) => model.name === name) : undefined;
    const choices = pluginChoices(workers, models);
    const chosen = choices.find((choice) => choice.name === draft.plugin.trim());
    const runsIt = workers.some((worker) => worker.plugins?.some((plugin) => plugin.name === draft.plugin.trim()) ?? false);
    const typedKinds = splitList(draft.kinds);
    const typedBackends = splitList(draft.gpu);
    const hashing = locals.filter((local) => local.sha256 === null && local.error === null && local.stage !== "stopped");
    const toSend = locals.filter((local) => local.held !== true);
    const sendBytes = toSend.reduce((sum, local) => sum + local.size, 0);
    const sentBytes = toSend.reduce((sum, local) => sum + (local.uploaded ? local.size : (local.sentBytes ?? 0)), 0);
    const advanced = shown.some((problem) => problem.field === "gpu" || problem.field === "vramGb" || problem.field === "ramGb" || problem.field === "defaults" || problem.field === "source");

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

    const label = phase === "uploading" ? `Uploading… ${sendBytes === 0 ? 100 : Math.floor((sentBytes / sendBytes) * 100)}%` : phase === "adding" ? "Adding…" : hashing.length > 0 ? `Hashing ${hashing.length === 1 ? "a file" : `${hashing.length} files`}…` : base === null ? "Add the model" : "Add the version";

    return (
        <form
            class="card form form-wide version-form"
            onSubmit={(event) => {
                event.preventDefault();
                if (phase === null) void submit();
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
                    ? "A model is a set of files, each with the role it plays for the plugin that runs it. Once added, quests name it, and peons fetch its files by their hashes."
                    : `It starts as version ${base.version} is: change what differs. Once added, ${base.name} points at it; version ${base.version} stays, and the name can be pointed back at it.`}
            </p>

            {base === null && (
                <>
                    <label for="model-name">Name</label>
                    <input id="model-name" type="text" autoComplete="off" spellcheck={false} value={draft.name} placeholder="my-image-model" onInput={(event) => set({ name: (event.target as HTMLInputElement).value })} />
                    <Note problem={problemOf("name")}>{existing !== undefined ? `There is a model ${existing.name} already: this adds a version to it.` : "What quests name it by: letters, digits, dots, dashes and underscores."}</Note>
                </>
            )}

            <label for="model-plugin">Plugin</label>
            <input id="model-plugin" type="text" autoComplete="off" spellcheck={false} list="model-plugins" value={draft.plugin} placeholder="The plugin that runs it" onInput={(event) => set({ plugin: (event.target as HTMLInputElement).value })} />
            <datalist id="model-plugins">
                {choices.map((choice) => (
                    <option key={choice.name} value={choice.name} />
                ))}
            </datalist>
            <Note problem={problemOf("plugin")}>{draft.plugin.trim() !== "" && !runsIt ? `No peon of this tAIvern has said it runs ${draft.plugin.trim()}: quests for this model wait until one does.` : null}</Note>

            <label for="model-plugin-version">
                Plugin version, at least <span class="muted">(optional)</span>
            </label>
            <input id="model-plugin-version" type="text" autoComplete="off" spellcheck={false} list="model-plugin-versions" value={draft.pluginVersion} placeholder="Any version" onInput={(event) => set({ pluginVersion: (event.target as HTMLInputElement).value })} />
            <datalist id="model-plugin-versions">
                {chosen?.versions.map((version) => (
                    <option key={version} value={version} />
                ))}
            </datalist>
            <Note problem={problemOf("pluginVersion")}>Peons take its quests only with this version of the plugin, or a newer one.</Note>

            <label for="model-kinds">Kinds of quest</label>
            <input id="model-kinds" type="text" autoComplete="off" spellcheck={false} value={draft.kinds} placeholder="image.generate, image.edit" onInput={(event) => set({ kinds: (event.target as HTMLInputElement).value })} />
            <Suggestions items={(chosen?.kinds ?? []).filter((kind) => !typedKinds.includes(kind))} onPick={(kind) => set({ kinds: [...typedKinds, kind].join(", ") })} />
            <Note problem={problemOf("kinds")}>{null}</Note>

            <fieldset
                class={dropping ? "model-files-field dropping" : "model-files-field"}
                onDragOver={(event) => {
                    if (!event.dataTransfer?.types.includes("Files")) return;
                    event.preventDefault();
                    setDropping(true);
                }}
                onDragLeave={() => setDropping(false)}
                onDrop={(event) => {
                    event.preventDefault();
                    setDropping(false);
                    replacing.current = null;
                    addLocal([...(event.dataTransfer?.files ?? [])]);
                }}
            >
                <legend>Files</legend>
                {draft.files.length > 0 && (
                    <div class="file-rows">
                        {draft.files.map((row) => (
                            <FileRowView key={row.origin} row={row} problems={shown.filter((problem) => problem.row === row)} busy={phase !== null} onRole={(role) => setRole(row, role)} onReplace={() => pick(row.origin)} onRemove={() => remove(row)} />
                        ))}
                    </div>
                )}
                <datalist id="model-roles">
                    {roleChoices(models).map((role) => (
                        <option key={role} value={role} />
                    ))}
                </datalist>
                <div class="file-adders">
                    <button type="button" class="button" disabled={phase !== null} onClick={() => pick(null)}>
                        Choose files on this computer
                    </button>
                    <button type="button" class="button" disabled={phase !== null} onClick={() => setHubOpen(!hubOpen)} aria-expanded={hubOpen}>
                        From Hugging Face
                    </button>
                    <span class="muted small">or drop files here</span>
                </div>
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
                {hubOpen && <HubPicker onAdd={addFromHub} onClose={() => setHubOpen(false)} onForm={(url) => draft.files.some((row) => row.origin.from === "hub" && row.origin.file.url === url)} />}
                {store.data !== null && locals.length > 0 &&<CorsNote bucket={store.data.bucket} endpoint={store.data.endpoint} />}
                <Note problem={problemOf("files")}>{draft.files.length === 0 ? null : `${draft.files.length === 1 ? "1 file" : `${draft.files.length} files`}, ${bytes(draft.files.reduce((sum, row) => sum + (row.origin.from === "disk" ? row.origin.local.size : row.origin.file.size), 0))} in all.`}</Note>
            </fieldset>

            <label for="model-licence">
                Licence <span class="muted">(optional)</span>
            </label>
            <input id="model-licence" type="text" autoComplete="off" value={draft.licence} placeholder="Such as apache-2.0, or the licence's name" onInput={(event) => set({ licence: (event.target as HTMLInputElement).value })} />
            <Note problem={problemOf("licence")}>Once others run peons, each accepts only the licences its owner chooses.</Note>

            <details class="more" open={advanced || undefined}>
                <summary>What it needs, its defaults, and where it came from</summary>
                <div class="details-fields">
                    <label for="model-gpu">
                        GPU backends <span class="muted">(optional)</span>
                    </label>
                    <input id="model-gpu" type="text" autoComplete="off" spellcheck={false} value={draft.gpu} placeholder="cuda, vulkan: any one of them" onInput={(event) => set({ gpu: (event.target as HTMLInputElement).value })} />
                    <Suggestions items={backendChoices(workers).filter((backend) => !typedBackends.includes(backend))} onPick={(backend) => set({ gpu: [...typedBackends, backend].join(", ") })} />
                    <Note problem={problemOf("gpu")}>Leave it empty for a model that runs without a GPU, or on any.</Note>
                    <div class="field-pair">
                        <div>
                            <label for="model-vram">
                                VRAM, GB <span class="muted">(optional)</span>
                            </label>
                            <input id="model-vram" type="text" inputMode="decimal" autoComplete="off" value={draft.vramGb} placeholder="On one GPU" onInput={(event) => set({ vramGb: (event.target as HTMLInputElement).value })} />
                            <Note problem={problemOf("vramGb")}>{null}</Note>
                        </div>
                        <div>
                            <label for="model-ram">
                                RAM, GB <span class="muted">(optional)</span>
                            </label>
                            <input id="model-ram" type="text" inputMode="decimal" autoComplete="off" value={draft.ramGb} placeholder="On the machine" onInput={(event) => set({ ramGb: (event.target as HTMLInputElement).value })} />
                            <Note problem={problemOf("ramGb")}>{null}</Note>
                        </div>
                    </div>
                    <label for="model-defaults">
                        The plugin's defaults <span class="muted">(optional, JSON)</span>
                    </label>
                    <textarea id="model-defaults" rows={4} spellcheck={false} value={draft.defaults} placeholder={'{ "steps": 30 }'} onInput={(event) => set({ defaults: (event.target as HTMLTextAreaElement).value })} />
                    <Note problem={problemOf("defaults")}>Settings the plugin gets with each quest, under the quest's own.</Note>
                    <label for="model-source">
                        Source <span class="muted">(optional)</span>
                    </label>
                    <input id="model-source" type="text" autoComplete="off" spellcheck={false} value={draft.source} placeholder="Where it came from" onInput={(event) => set({ source: (event.target as HTMLInputElement).value })} />
                    <Note problem={problemOf("source")}>Files from the hub fill it in.</Note>
                </div>
            </details>

            {phase === "uploading" && sendBytes > 0 && (
                <div class="upload-progress">
                    <ProgressBar step={sentBytes} steps={sendBytes} label="Upload" />
                    <span class="muted small">
                        {bytes(sentBytes)} of {bytes(sendBytes)} sent to this tAIvern's store
                    </span>
                </div>
            )}
            <ErrorNote error={failure} />
            {shown.length > 0 && <p class="error-note">Some of it needs fixing first: see above.</p>}
            <div class="form-actions">
                <button type="submit" class="button button-primary" disabled={phase !== null || hashing.length > 0}>
                    {label}
                </button>
                <button type="button" class="button" disabled={phase === "adding"} onClick={props.onCancel}>
                    Cancel
                </button>
            </div>
        </form>
    );
}

/** A hint under a field, or what is wrong with it once the form was sent. */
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

function FileRowView({ row, problems, busy, onRole, onReplace, onRemove }: { row: FileRow; problems: Problem[]; busy: boolean; onRole: (role: string) => void; onReplace: () => void; onRemove: () => void }) {
    const origin = row.origin;
    return (
        <div class="file-row">
            <input class="file-role" type="text" autoComplete="off" spellcheck={false} list="model-roles" aria-label="Its role" value={row.role} placeholder="Role, such as diffusion" onInput={(event) => onRole((event.target as HTMLInputElement).value)} />
            <div class="file-row-main">
                {origin.from === "disk" ? <LocalFileView local={origin.local} /> : <RemoteFileView origin={origin} />}
                {problems.map((problem) => (
                    <p key={problem.message} class="field-problem small">
                        {problem.message}
                    </p>
                ))}
            </div>
            <div class="file-row-actions">
                {origin.from === "disk" && origin.local.stage === "failed" && !busy && (
                    <button type="button" class="button button-small" onClick={() => void (origin.local.sha256 === null ? origin.local.prepare() : origin.local.upload().catch(() => {}))}>
                        Try again
                    </button>
                )}
                {origin.from !== "hub" && (
                    <button type="button" class="button button-small" disabled={busy} onClick={onReplace} title="Put a file from this computer in its place, in the same role">
                        Replace
                    </button>
                )}
                <button type="button" class="button button-small button-danger" disabled={busy} onClick={onRemove} aria-label={`Take ${row.role === "" ? "this file" : row.role} off`}>
                    Remove
                </button>
            </div>
        </div>
    );
}

/** A file from this computer: its name and size, and how far it is from hashed to uploaded. */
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
                    <ProgressBar step={local.hashedBytes} steps={local.size} label={`Hashing ${local.name}`} />
                    <span class="muted small">Hashing: {bytes(local.hashedBytes)} of {bytes(local.size)}</span>
                </div>
            )}
            {stage === "uploading" && (
                <div class="file-row-progress">
                    <ProgressBar step={local.sentBytes ?? 0} steps={local.size} label={`Uploading ${local.name}`} />
                    <span class="muted small">Uploading: {bytes(local.sentBytes ?? 0)} of {bytes(local.size)}</span>
                </div>
            )}
            {local.sha256 !== null && (
                <code class="muted small" title={local.sha256}>
                    {shortId(local.sha256)}
                </code>
            )}
            {stage === "failed" && local.error !== null && <p class="field-problem small">{local.error.message}</p>}
        </>
    );
}

/** A file kept from an earlier version, or from the hub: where peons fetch it, by its hash. */
function RemoteFileView({ origin }: { origin: Exclude<FileOrigin, { from: "disk" }> }) {
    const file = origin.file;
    return (
        <>
            <div class="file-row-title">
                <span class="file-name">{origin.from === "hub" ? origin.path : `As in version ${origin.version}`}</span>
                <span class="muted small">{bytes(file.size)}</span>
                <span class="muted small">{origin.from === "hub" ? `from ${origin.model.repo}` : file.url === null ? "in this tAIvern's store" : `from ${hostOf(file.url)}`}</span>
            </div>
            <code class="muted small" title={file.sha256}>
                {shortId(file.sha256)}
            </code>
        </>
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
