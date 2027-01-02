// A tAIvern's models: each name, the version it points at, and the versions before it, with what runs each, its files and
// which peons hold it. Its owner (and admins) add models here and update them, from files on this computer or on the hub,
// with what is newer or bigger on the hub found for them (src/model-updates.ts), or add the models its peons already hold from the owner's other tAIverns (CONTEXT.md, decision 66); point a name back at an
// older version, and remove older versions or a whole model, whose files the tAIvern's bucket then deletes once nothing
// names them (decision 61); agents add them through the API (DESIGN.md, "Adding a model").

import type { Model, ModelVersion, PluginRole, WorkerStatus } from "@taiverns/shared";
import { Fragment } from "preact";
import { useState } from "preact/hooks";
import { api } from "../api";
import { FileFacts } from "../components/file-facts";
import { fetcher } from "../components/hub-reader";
import { BetterFiles, FetchNext, UpdateNote } from "../components/model-updates";
import { PeonModels } from "../components/peon-models";
import { Chip, Empty, ErrorNote, Fact, Facts, JsonView, Loading, Time } from "../components/ui";
import { VersionForm } from "../components/version-form";
import type { PoolNames } from "../context";
import { bytes } from "../format";
import { useAction, useLoad } from "../hooks";
import { type HubModel, sourcePage, sourceRepo } from "../hub";
import { useRepos } from "../hub-repos";
import { mostVramGb, reposOf, updateState, type UpdateState, versionIs } from "../model-updates";
import { holders, pluginChoices } from "../model-versions";
import { requirements, versionLabel } from "../words";

/** The form open on the tab: for a new model, or to update the one whose current version is `base`. */
type Adding = { base: ModelVersion | null };

/** What was just added: a model, or the next version of the one that was as `before` says. */
type Added = { version: ModelVersion; created: boolean; before: ModelVersion | null };

export function ModelsTab({ poolId, owns, workers, names, now }: { poolId: string; owns: boolean; workers: WorkerStatus[] | null; names: PoolNames; now: number }) {
    const models = useLoad(() => api.models(poolId), [poolId], 30_000);
    const [adding, setAdding] = useState<Adding | null>(null);
    const [added, setAdded] = useState<Added | null>(null);
    const [copied, setCopied] = useState<ModelVersion[] | null>(null);
    // Only those who can update a model ask the hub about it.
    const repos = useRepos(fetcher, owns ? [...new Set((models.data ?? []).flatMap((model) => reposOf(model.current)))].sort() : []);
    if (models.data === null) return models.error === null ? <Loading /> : <ErrorNote error={models.error} />;
    const plugins = pluginChoices(workers ?? [], models.data);
    const open = (base: ModelVersion | null) => {
        setAdded(null);
        setCopied(null);
        setAdding({ base });
        window.scrollTo({ top: 0, behavior: "smooth" });
    };
    return (
        <>
            <p class="lead small">
                This tAIvern's own models, which no other tAIvern sees. Each is a set of files, and the plugin that runs them. Updating a model changes its files for new quests; what it was stays as an older version, so that old quests can be run again, and you can go back to it.
            </p>
            {owns && adding === null && (
                <div class="toolbar">
                    <button type="button" class="button button-primary" onClick={() => open(null)}>
                        Add a model
                    </button>
                </div>
            )}
            {added !== null && (
                <div class="card callout callout-good" role="status">
                    {!added.created
                        ? (
                            <p>
                                Nothing changed: <strong>{added.version.name}</strong> is just like it already.
                            </p>
                        )
                        : (
                            <p>
                                <strong>{added.version.name}</strong> {added.before === null ? "is added: quests can ask for it by that name." : "is updated: new quests for it run with the new files."}
                            </p>
                        )}
                    {added.created && <FetchNext poolId={poolId} version={added.version} size={sizeOf(added.version.files.filter((file) => !added.before?.files.some((had) => had.sha256 === file.sha256)))} workers={workers ?? []} names={names} />}
                    {added.created && added.before !== null && <p class="muted">The files from before the update stay on each peon's disk, to go back to. Its Setup tab removes them.</p>}
                    <button type="button" class="button button-small" onClick={() => setAdded(null)}>
                        Done
                    </button>
                </div>
            )}
            {copied !== null && (
                <div class="card callout callout-good" role="status">
                    <p>
                        {copied.map((version, index) => (
                            <Fragment key={versionLabel(version)}>
                                {index > 0 && ", "}
                                <strong>{versionLabel(version)}</strong>
                            </Fragment>
                        ))} {copied.length === 1 ? "is" : "are"} added, from what your peons hold: new quests for {copied.length === 1 ? "it" : "them"} run on those peons with nothing to download.
                    </p>
                    <button type="button" class="button button-small" onClick={() => setCopied(null)}>
                        Done
                    </button>
                </div>
            )}
            {adding !== null && (
                <VersionForm
                    key={adding.base === null ? "new" : versionLabel(adding.base)}
                    poolId={poolId}
                    base={adding.base}
                    models={models.data}
                    workers={workers ?? []}
                    repos={repos}
                    onCancel={() => setAdding(null)}
                    onAdded={async (result) => {
                        setAdding(null);
                        setAdded({ ...result, before: adding.base });
                        await models.refresh();
                    }}
                />
            )}
            {owns && adding === null && workers !== null && (
                <PeonModels
                    poolId={poolId}
                    models={models.data}
                    workers={workers}
                    names={names}
                    onAdded={async (versions) => {
                        setAdded(null);
                        setCopied(versions);
                        await models.refresh();
                    }}
                />
            )}
            {models.data.length === 0 && adding === null && (owns ? <NoModelsYet poolId={poolId} /> : <Empty title="No models yet." />)}
            {models.data.map((model) => <ModelCard key={model.name} poolId={poolId} model={model} owns={owns} workers={workers} names={names} now={now} repos={owns ? repos : null} roles={plugins.find((plugin) => plugin.name === model.current.plugin)?.roles ?? null} changed={models.refresh} onUpdate={() => open(model.current)} />)}
        </>
    );
}

const sizeOf = (files: { size: number }[]) => files.reduce((sum, file) => sum + file.size, 0);

function NoModelsYet({ poolId }: { poolId: string }) {
    return (
        <Empty title="No models yet.">
            <p>Add one here, from files on this computer, which go up to this tAIvern's store, or from Hugging Face, where peons download them.</p>
            <details class="help">
                <summary>Adding models from a script or an agent</summary>
                <p>With your account key, or one of your quest givers' keys (an agent on one of your projects). From a model hub, by its files' hashes:</p>
                <pre class="command">
                    taiverns model add-hf --server {window.location.origin} --key &lt;your key&gt; --pool {poolId} --name my-image-model --repo my-org/my-image-model --file diffusion=model.safetensors --plugin &lt;plugin&gt; --kind image.generate
                </pre>
                <p>Or from files on a machine:</p>
                <pre class="command">
                    taiverns model add-local --server {window.location.origin} --key &lt;your key&gt; --pool {poolId} --name my-image-model --file diffusion=./model.safetensors --plugin &lt;plugin&gt; --kind image.generate
                </pre>
            </details>
        </Empty>
    );
}

function ModelCard(props: { poolId: string; model: Model; owns: boolean; workers: WorkerStatus[] | null; names: PoolNames; now: number; repos: ReadonlyMap<string, HubModel | Error> | null; roles: PluginRole[] | null; changed: () => Promise<void>; onUpdate: () => void }) {
    const { poolId, model, owns, workers, names, now, repos, roles, changed } = props;
    const vramGb = mostVramGb(workers ?? [], model.current.plugin);
    const updates = repos === null ? null : updateState(model.current, repos, vramGb);
    const [open, setOpen] = useState(false);
    const versions = useLoad(() => (open ? api.modelVersions(poolId, model.name) : Promise.resolve(null)), [poolId, model.name, open, model.versions, model.current.version]);
    const point = useAction(async (version: number) => {
        await api.setCurrentVersion(poolId, model.name, version);
        await changed();
    });
    const removeVersion = useAction(async (version: number) => {
        await api.removeModelVersion(poolId, model.name, version);
        await changed();
    });
    const removeModel = useAction(async () => {
        await api.removeModel(poolId, model.name);
        await changed();
    });
    const filesGo = "Its record stays, and quests that ran it still name it, but it can't run again, and the tAIvern's bucket deletes its files once no other version names them, after the time on the Settings tab.";
    // One card a model, its name the heading: what it runs on, its files and its older versions all inside it.
    return (
        <section class="card model-card">
            <header class="model-card-header">
                <h2>
                    {model.name} <span class="muted model-card-version">{versionIs(model.current, roles) ?? `version ${model.current.version}`}</span>
                </h2>
                {(owns || model.versions > 1) && (
                    <div class="section-actions">
                        {owns && (
                            <button type="button" class={updates?.state === "better" ? "button button-small button-primary" : "button button-small"} onClick={props.onUpdate} title="Change its files, for newer, bigger or smaller ones, or its settings">
                                Update
                            </button>
                        )}
                        {owns && (
                            <button
                                type="button"
                                class="button button-small button-danger"
                                disabled={removeModel.busy}
                                onClick={() => window.confirm(`Remove ${model.name}, with all its ${model.versions === 1 ? "version" : `${model.versions} versions`}? ${filesGo} The name can be used again for a new model.`) && void removeModel.run()}
                            >
                                Remove the model
                            </button>
                        )}
                        {model.versions > 1 && (
                            <button type="button" class="button button-small" aria-expanded={open} onClick={() => setOpen(!open)}>
                                {open ? "Hide older versions" : model.versions === 2 ? "1 older version" : `${model.versions - 1} older versions`}
                            </button>
                        )}
                    </div>
                )}
            </header>
            <ErrorNote error={removeModel.error} />
            {updates?.state === "better" && <BetterFiles files={updates.files} vramGb={vramGb} />}
            <VersionView version={model.current} workers={workers} names={names} now={now} updates={updates === null ? null : { state: updates, vramGb }} />
            {open && (
                <>
                    <ErrorNote error={point.error} />
                    <ErrorNote error={removeVersion.error} />
                    {versions.data === null
                        ? (
                            versions.error === null ? <Loading /> : <ErrorNote error={versions.error} />
                        )
                        : (
                            <div class="older-versions">
                                {versions.data
                                    .filter((version) => version.version !== model.current.version)
                                    .map((version) => (
                                        <div key={version.version} class="older-version">
                                            <header class="older-version-header">
                                                <h3>
                                                    Version {version.version} {versionIs(version, roles) !== null && <span class="muted model-card-version">{versionIs(version, roles)}</span>}
                                                </h3>
                                                {owns && (
                                                    <button
                                                        type="button"
                                                        class="button button-small button-danger"
                                                        disabled={removeVersion.busy}
                                                        onClick={() => window.confirm(`Remove version ${version.version} of ${model.name}? ${filesGo}`) && void removeVersion.run(version.version)}
                                                    >
                                                        Remove this version
                                                    </button>
                                                )}
                                                {owns && (
                                                    <button type="button" class="button button-small" disabled={point.busy} onClick={() => void point.run(version.version)} title={`Point ${model.name} at version ${version.version}: new quests run with it.`}>
                                                        Use this version
                                                    </button>
                                                )}
                                            </header>
                                            <VersionView version={version} workers={workers} names={names} now={now} updates={null} />
                                        </div>
                                    ))}
                            </div>
                        )}
                </>
            )}
        </section>
    );
}

/** `updates` is what is known of better files for it, which only an owner sees, of the version a model is at. */
function VersionView({ version, workers, names, now, updates }: { version: ModelVersion; workers: WorkerStatus[] | null; names: PoolNames; now: number; updates: { state: UpdateState; vramGb: number | null } | null }) {
    const needs = requirements(version.requirements);
    const size = sizeOf(version.files);
    const hub = version.source === null ? null : sourcePage(version.source);
    const by = addedBy(version, names);
    return (
        <div class="model-version">
            <Facts>
                <Fact label="Runs on">
                    the plugin <strong>{version.plugin}</strong>
                    {version.pluginVersion !== null && <>, version {version.pluginVersion} or newer</>}
                </Fact>
                <Fact label="For quests">
                    {version.kinds.map((kind) => (
                        <span key={kind} class="tag">
                            {kind}
                        </span>
                    ))}
                </Fact>
                <Fact label="Needs">{needs === null ? <span class="muted">nothing in particular</span> : needs}</Fact>
                <Fact label="Licence">{version.licence === null ? <span class="muted">not given</span> : version.licence}</Fact>
                <Fact label="Peons">{workers === null ? <span class="muted">…</span> : <Holders version={version} workers={workers} names={names} size={size} />}</Fact>
                {version.source !== null && (
                    <Fact label="Source">
                        {hub === null
                            ? (
                                version.source
                            )
                            : (
                                <a href={hub} target="_blank" rel="noreferrer" title={version.source}>
                                    {sourceRepo(version.source)} on Hugging Face
                                </a>
                            )}
                    </Fact>
                )}
                <Fact label="Added">
                    <Time instant={version.createdAt} now={now} />
                    {by !== null && ` by ${by}`}, as version {version.version}
                </Fact>
                {updates !== null && (
                    <Fact label="Updates">
                        <UpdateNote {...updates} />
                    </Fact>
                )}
            </Facts>
            <h4 class="model-files-title">
                {version.files.length === 1 ? "1 file" : `${version.files.length} files`}, {bytes(size)}
            </h4>
            <ul class="model-files">
                {version.files.map((file) => (
                    <li key={`${file.role}-${file.sha256}`}>
                        <span class="tag" title={file.sha256}>{file.role}</span>
                        <FileFacts file={file} unnamed="" />
                    </li>
                ))}
            </ul>
            {version.defaults !== null && (
                <details class="model-defaults">
                    <summary>The plugin's defaults</summary>
                    <JsonView value={version.defaults} label={`The defaults of ${versionLabel(version)}`} />
                </details>
            )}
        </div>
    );
}

/** Which peons hold a version, as each last said: loaded, or in its cache; offline ones as they were. */
function Holders({ version, workers, names, size }: { version: ModelVersion; workers: WorkerStatus[]; names: PoolNames; size: number }) {
    const held = holders(workers, version);
    if (held.loaded.length === 0 && held.onDisk.length === 0) return <span class="muted">none has it yet: fetch it, {bytes(size)}, on a peon's Setup tab.</span>;
    const peon = (worker: WorkerStatus) => (
        <span key={worker.id} class={worker.activity === "offline" ? "holder holder-offline" : "holder"} title={worker.activity === "offline" ? "Offline: as it last said" : undefined}>
            {names.key(worker.id)}
            {worker.activity === "offline" && <Chip tone="quiet">offline</Chip>}
        </span>
    );
    // "desktop-gpu, laptop": names apart, which ran together when only a space parted them.
    const listed = (some: WorkerStatus[]) =>
        some.map((worker, index) => (
            <Fragment key={worker.id}>
                {index > 0 && ", "}
                {peon(worker)}
            </Fragment>
        ));
    return (
        <div class="holders">
            {held.loaded.length > 0 && <div>loaded on {listed(held.loaded)}</div>}
            {held.onDisk.length > 0 && <div>in the cache of {listed(held.onDisk)}</div>}
        </div>
    );
}

/** Who added a version: the peon or quest giver whose key it was, or else the member, who adds from this dashboard with a key of their own. */
function addedBy(version: ModelVersion, names: PoolNames): string | null {
    const key = version.keyId !== null ? names.keyById(version.keyId) : null;
    if (key !== null) return key.name;
    if (version.accountId !== null) return names.account(version.accountId);
    return version.keyId !== null ? names.key(version.keyId) : null;
}
