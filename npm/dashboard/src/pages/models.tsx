// A tAIvern's models: each name, the version it points at, and the versions before it. Models are added through the
// API, by patrons or their agents with a key (DESIGN.md, "Adding a model"); here they are seen, and a name can be pointed
// back at an older version.

import type { Model, ModelFile, ModelVersion } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Empty, ErrorNote, Loading, Section, Time } from "../components/ui";
import type { PoolNames } from "../context";
import { bytes, shortId } from "../format";
import { useAction, useLoad } from "../hooks";
import { requirements } from "../words";

export function ModelsTab({ poolId, names, now }: { poolId: string; names: PoolNames; now: number }) {
    const models = useLoad(() => api.models(poolId), [poolId], 30_000);
    if (models.data === null) return models.error === null ? <Loading /> : <ErrorNote error={models.error} />;
    return (
        <>
            <p class="lead small">
                This tAIvern's own models, which no other tAIvern sees. Its owner and its quest givers add them. A model's name points at one of its versions, and each version is a set of files, known by their hashes. Adding a version moves the name; older versions stay, so that old quests can be run again.
            </p>
            {models.data.length === 0 && (
                <Empty title="No models yet.">
                    <p>Its owner, or a quest giver (an agent on a project), adds models through the API, with an owner's or a quest giver's key. From a model hub, by its files' hashes:</p>
                    <pre class="command">
                        taiverns model add-hf --server {window.location.origin} --key &lt;an owner's or quest giver's key&gt; --pool {poolId} --name my-image-model --repo my-org/my-image-model --file diffusion=model.safetensors --plugin &lt;plugin&gt; --kind image.generate
                    </pre>
                    <p>Or from files on a machine, which go up to this tAIvern's store:</p>
                    <pre class="command">
                        taiverns model add-local --server {window.location.origin} --key &lt;an owner's or quest giver's key&gt; --pool {poolId} --name my-image-model --file diffusion=./model.safetensors --plugin &lt;plugin&gt; --kind image.generate
                    </pre>
                </Empty>
            )}
            {models.data.map((model) => (
                <ModelCard key={model.name} poolId={poolId} model={model} names={names} now={now} changed={models.refresh} />
            ))}
        </>
    );
}

function ModelCard({ poolId, model, names, now, changed }: { poolId: string; model: Model; names: PoolNames; now: number; changed: () => Promise<void> }) {
    const [open, setOpen] = useState(false);
    const versions = useLoad(() => (open ? api.modelVersions(poolId, model.name) : Promise.resolve(null)), [poolId, model.name, open, model.versions, model.current.version]);
    const point = useAction(async (version: number) => {
        await api.setCurrentVersion(poolId, model.name, version);
        await changed();
    });
    return (
        <Section
            title={
                <>
                    <span class="model">{model.name}</span> <span class="muted small">version {model.current.version}</span>
                </>
            }
            actions={model.versions > 1 && <button type="button" class="button button-small" onClick={() => setOpen(!open)}>{open ? "Hide older versions" : `All ${model.versions} versions`}</button>}
        >
            <VersionView version={model.current} names={names} now={now} />
            {open && (
                <>
                    <ErrorNote error={point.error} />
                    {versions.data === null ? (
                        <Loading />
                    ) : (
                        <div class="list">
                            {versions.data
                                .filter((version) => version.version !== model.current.version)
                                .map((version) => (
                                    <div key={version.version} class="row">
                                        <div class="row-main">
                                            <div class="row-title">Version {version.version}</div>
                                            <VersionView version={version} names={names} now={now} />
                                        </div>
                                        <div class="row-side">
                                            <button type="button" class="button button-small" disabled={point.busy} onClick={() => void point.run(version.version)} title={`Point ${model.name} at version ${version.version}: new quests run with it.`}>
                                                Use this version
                                            </button>
                                        </div>
                                    </div>
                                ))}
                        </div>
                    )}
                </>
            )}
        </Section>
    );
}

function VersionView({ version, names, now }: { version: ModelVersion; names: PoolNames; now: number }) {
    const needs = requirements(version.requirements);
    const size = version.files.reduce((sum, file) => sum + file.size, 0);
    return (
        <div class="model-version">
            <div class="row-meta">
                For {version.kinds.map((kind) => <span key={kind} class="tag">{kind}</span>)} via {version.plugin}
                {version.pluginVersion !== null && ` ${version.pluginVersion} or newer`}
                {needs !== null && ` · needs ${needs}`}
                {version.licence !== null && ` · licence: ${version.licence}`}
            </div>
            <ul class="model-files">
                {version.files.map((file) => (
                    <li key={`${file.role}-${file.sha256}`}>
                        <span class="tag">{file.role}</span> {bytes(file.size)} <span class="muted small" title={file.sha256}>{shortId(file.sha256)}</span> <span class="muted small">{where(file)}</span>
                    </li>
                ))}
            </ul>
            <div class="muted small">
                {bytes(size)} in all · added <Time instant={version.createdAt} now={now} />
                {version.keyId !== null && ` by ${names.key(version.keyId)}`}
                {version.source !== null && ` · from ${version.source}`}
            </div>
        </div>
    );
}

/** Where a peon fetches a file from: its own url's host, or the tAIvern's store. */
function where(file: ModelFile): string {
    if (file.url === null) return "in this tAIvern's store";
    try {
        return `from ${new URL(file.url).host}`;
    } catch {
        return "from its url";
    }
}
