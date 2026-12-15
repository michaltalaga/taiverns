// On a tAIvern's Models tab, for its owner: the models its peons already hold, from the user's other tAIverns, which it
// doesn't have yet, each added with a click, or all at once (CONTEXT.md, decision 66). Added, a model is this tAIvern's
// own, just as it is in the other: its name, files, plugin and the rest.

import type { Model, ModelVersion, WorkerStatus } from "@taiverns/shared";
import { Fragment } from "preact";
import { useMemo } from "preact/hooks";
import { api } from "../api";
import { type PoolNames, useMe } from "../context";
import { bytes } from "../format";
import { useAction, useLoad } from "../hooks";
import { addable, addedWithAll, copyRequest, type Offer, offers, readOthers } from "../peon-models";
import { ErrorNote, Section } from "./ui";

export function PeonModels({ poolId, models, workers, names, onAdded }: { poolId: string; models: Model[]; workers: WorkerStatus[]; names: PoolNames; onAdded: (added: ModelVersion[]) => Promise<void> }) {
    const me = useMe();
    const peons = workers.map((worker) => worker.id).sort();
    const read = useLoad(
        async () => {
            if (peons.length === 0) return null;
            const [pools, store] = await Promise.all([api.pools(), api.store(poolId)]);
            const mine = pools.filter((pool) => me.pools.includes(pool.id));
            return { ...(await readOthers(api, poolId, peons, mine, store !== null)), hasStore: store !== null };
        },
        [poolId, peons.join(","), me.pools.join(",")],
        60_000,
    );
    const list = useMemo(() => (read.data === null ? null : offers({ models, workers }, read.data.others, read.data.held)), [read.data, models, workers]);
    const add = useAction(async (offer: Offer) => {
        const added = await api.addModelVersion(poolId, offer.version.name, copyRequest(offer.version));
        await onAdded([added.version]);
    });
    const withAll = list?.filter(addedWithAll) ?? [];
    const addAll = useAction(async () => {
        const added: ModelVersion[] = [];
        try {
            for (const offer of withAll) added.push((await api.addModelVersion(poolId, offer.version.name, copyRequest(offer.version))).version);
        } finally {
            if (added.length > 0) await onAdded(added);
        }
    });
    if (list === null) return read.error === null ? null : <ErrorNote error={read.error} />;
    if (list.length === 0) return null;
    const busy = add.busy || addAll.busy;
    return (
        <Section
            title="Models your peons already have"
            count={list.length}
            actions={withAll.length === 0 ? undefined : (
                <button type="button" class="button button-primary button-small" disabled={busy} onClick={() => void addAll.run()}>
                    {withAll.length === list.length ? `Add all ${withAll.length}` : `Add the ${withAll.length} that can go in at once`}
                </button>
            )}
        >
            <p class="lead small">
                Models of your other tAIverns that this tAIvern's peons hold, loaded or in their cache, and that this tAIvern doesn't have yet. Added here, each is this tAIvern's own, just as it is there, and its quests run on those peons with nothing to download.
            </p>
            <ErrorNote error={addAll.error} />
            <ErrorNote error={add.error} />
            <div class="list">
                {list.map((offer) => <OfferRow key={offer.from.map((from) => `${from.pool.id}/${offer.version.name}@${from.version}`).join(" ")} offer={offer} names={names} hasStore={read.data!.hasStore} busy={busy} onAdd={() => void add.run(offer)} />)}
            </div>
        </Section>
    );
}

function OfferRow({ offer, names, hasStore, busy, onAdd }: { offer: Offer; names: PoolNames; hasStore: boolean; busy: boolean; onAdd: () => void }) {
    const { version } = offer;
    const size = version.files.reduce((sum, file) => sum + file.size, 0);
    const from = offer.from.map((source) => `${source.pool.name}'s version ${source.version}`).join(", ");
    // "Its model file", "Its diffusion and vae files": by role, which every file has, where its name may be none.
    const roles = offer.missing.map((file) => file.role);
    const missing = `Its ${roles.length === 1 ? roles[0] : `${roles.slice(0, -1).join(", ")} and ${roles.at(-1)}`} ${roles.length === 1 ? "file has" : "files have"}`;
    return (
        <div class="row">
            <div class="row-main">
                <div class="row-title">
                    {version.name}
                    <span class="muted small">from {from}</span>
                </div>
                <div class="row-meta">
                    <span>
                        the plugin <strong>{version.plugin}</strong>
                    </span>
                    {version.kinds.map((kind) => (
                        <span key={kind} class="tag">
                            {kind}
                        </span>
                    ))}
                    <span>
                        · {version.files.length === 1 ? "1 file" : `${version.files.length} files`}, {bytes(size)}
                    </span>
                    <span>
                        · on {offer.peons.map((peon, index) => (
                            <Fragment key={peon.id}>
                                {index > 0 && ", "}
                                {names.key(peon.id)}
                            </Fragment>
                        ))}
                    </span>
                </div>
                {!addable(offer) && (
                    <p class="row-note row-note-warning">
                        {`${missing} no URL: ${offer.missing.length === 1 ? "it is" : "they are"} in ${offer.from[0]!.pool.name}'s store, which this tAIvern doesn't read, and a tAIvern holds only the files uploaded to it.`} {hasStore ? "Add the model with Add a model, from its files on your computer, which go up to this tAIvern's store." : "Connect a store on the Storage tab, then add the model with Add a model, from its files on your computer."}
                    </p>
                )}
                {addable(offer) && offer.replaces !== null && (
                    <p class="row-note row-note-warning">
                        This tAIvern's {version.name} has other files. Adding these makes them its next version, and new quests for {version.name} run with them; its version {offer.replaces.current.version} stays, to point back at. Adding all leaves it out.
                    </p>
                )}
                {addable(offer) && offer.replaces === null && offer.rival && <p class="row-note">Another of your tAIverns has another {version.name}: add the one you want here. Adding all leaves both out.</p>}
            </div>
            <div class="row-actions">
                <button type="button" class="button button-small" disabled={busy || !addable(offer)} onClick={onAdd}>
                    Add
                </button>
            </div>
        </div>
    );
}
