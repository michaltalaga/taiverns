// A tAIvern's store, for its owner: the bucket its files go to, connected here (CONTEXT.md, decision 36). Cloudflare has no
// way to grant another site a bucket by signing in, so the owner makes an API token for it in Cloudflare and pastes it
// here; the server checks it works before it keeps it, and never shows the secret again. Below it, what the tAIvern
// deletes from the bucket, by which times, what goes soon and what went (CONTEXT.md, decision 60).

import type { KeptFile, KeptFor, Pool, PoolStorage, PoolStore } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { type BucketForm, type BucketKind, connectRequest, emptyBucketForm, r2Endpoint, r2TokensPage } from "../buckets";
import { Empty, ErrorNote, Fact, Facts, Loading, Section, Tile } from "../components/ui";
import { bytes, shortId, when } from "../format";
import { useAction, useLoad } from "../hooks";
import { href } from "../router";
import { keptAfter, keptForWords } from "../words";

export function StorageTab({ pool }: { pool: Pool }) {
    const store = useLoad(() => api.store(pool.id), [pool.id]);
    const [connected, setConnected] = useState<PoolStore | null>(null);
    const disconnect = useAction(async () => {
        await api.disconnectStore(pool.id);
        setConnected(null);
        await store.refresh();
    });

    if (store.at === null) return store.error === null ? <Loading /> : <ErrorNote error={store.error} />;
    return (
        <Section title="Storage">
            <p class="muted small section-note">
                This tAIvern's files (quests' inputs, their loot, and models' files of its own) go to a bucket you connect: one of Cloudflare R2's, or any other S3-compatible store. Peons and quest givers send them
                straight to it, and you pay for what it holds.
            </p>
            {connected !== null && (
                <div class="card callout callout-good" role="status">
                    <h2>The bucket {connected.bucket} is connected</h2>
                    <p>It took a test object and gave it back. New files of {pool.name} go to it from now on; any it lacks are uploaded again when next needed.</p>
                    <button type="button" class="button" onClick={() => setConnected(null)}>
                        Done
                    </button>
                </div>
            )}
            {store.data === null ? (
                <>
                    <Empty title="No bucket is connected.">Its quests' files go directly between quest giver and peon, and aren't kept: their pictures can't be shown here, and a model's own files must come from a URL.</Empty>
                    <ConnectForm
                        pool={pool}
                        onConnected={async (made) => {
                            setConnected(made);
                            await store.refresh();
                        }}
                    />
                </>
            ) : (
                <>
                    <Facts>
                        <Fact label="Bucket">{store.data.bucket}</Fact>
                        <Fact label="Endpoint">
                            <code>{store.data.endpoint}</code>
                        </Fact>
                        <Fact label="Access key id">
                            <code>{store.data.accessKeyId}</code>
                        </Fact>
                        <Fact label="Region">{store.data.region}</Fact>
                        <Fact label="Connected">{when(store.data.connectedAt)}</Fact>
                    </Facts>
                    <p class="muted small">The secret is kept by the server, which signs the links to the bucket with it, and is never shown again. To change the key or the bucket, disconnect it and connect again.</p>
                    <ErrorNote error={disconnect.error} />
                    <div class="form-actions">
                        <button
                            type="button"
                            class="button button-danger"
                            disabled={disconnect.busy}
                            onClick={() => window.confirm(`Disconnect ${store.data!.bucket} from ${pool.name}? Its files stay in the bucket, but the tAIvern stops using them: its quests' files then go directly between quest giver and peon, and files it needs from a store are uploaded again once one is connected.`) && disconnect.run()}
                        >
                            Disconnect
                        </button>
                    </div>
                    <Cleanup pool={pool} />
                </>
            )}
        </Section>
    );
}

/** What the tAIvern deletes from its bucket: the times, what it holds, what goes soon and what went. */
function Cleanup({ pool }: { pool: Pool }) {
    const storage = useLoad(() => api.storage(pool.id), [pool.id]);
    if (storage.data === null) return storage.error === null ? <Loading /> : <ErrorNote error={storage.error} />;
    const view: PoolStorage = storage.data;
    const waitsFor = view.deletesFrom !== null && Date.parse(view.deletesFrom) > Date.now() ? view.deletesFrom : null;
    return (
        <>
            <h2 class="cleanup-heading">What the tAIvern deletes from it</h2>
            <p class="muted small">
                A file goes once nothing needs it any more and its time has passed: a quest's inputs {keptAfter(view.times.inputsSeconds, "the quest ends")}, its loot {keptAfter(view.times.outputsSeconds, "the quest ends")}, a
                removed model version's files {keptAfter(view.times.modelFilesSeconds, "it is removed")}, and a file nothing named {keptAfter(view.times.unusedSeconds, "it came")}. A file another quest or a model still needs stays. Change the times on
                the <a href={href({ page: "pool", poolId: pool.id, tab: "settings" })}>Settings tab</a>.
            </p>
            {view.problem !== null && (
                <div class="card callout callout-warning" role="status">
                    <h2>{view.problem.code === "sharedBucket" ? "Nothing is deleted: another tAIvern uses this bucket too" : "Nothing was deleted: the bucket refused"}</h2>
                    <p>{view.problem.message}</p>
                    <p class="muted small">As of {when(view.problem.at)}; the tAIvern tries again within the hour.</p>
                </div>
            )}
            {waitsFor !== null && <p class="muted small">The tAIvern marked the bucket as its own, and deletes nothing before {when(waitsFor)}, a day later, in case another tAIvern uses it too.</p>}
            <div class="tiles">
                <Tile label="Held" value={bytes(view.held.bytes)} hint={files(view.held.files)} />
                <Tile label="Goes within a day" value={bytes(view.due.day.bytes)} hint={files(view.due.day.files)} tone={view.due.day.files > 0 ? "waiting" : undefined} />
                <Tile label="Goes within a week" value={bytes(view.due.week.bytes)} hint={files(view.due.week.files)} />
                <Tile label="Deleted so far" value={bytes(view.deleted.bytes)} hint={files(view.deleted.files)} />
            </div>
            <FileList title="Next to go" files={view.next} empty="Nothing is due: every file is still needed by an open quest or a model." />
            <FileList title="Deleted lately" files={view.recent} empty="Nothing has been deleted yet." />
        </>
    );
}

function FileList({ title, files: list, empty }: { title: string; files: KeptFile[]; empty: string }) {
    return (
        <>
            <h3 class="cleanup-heading">{title}</h3>
            {list.length === 0 ? (
                <p class="muted small">{empty}</p>
            ) : (
                <div class="list">
                    {list.map((file) => (
                        <div key={file.sha256} class="row">
                            <div class="row-main">
                                <div class="row-title">
                                    <code title={file.sha256}>{shortId(file.sha256)}</code>
                                </div>
                                <div class="row-meta">
                                    {bytes(file.size)} · {why(file.keptFor)} · {when(file.at)}
                                </div>
                            </div>
                        </div>
                    ))}
                </div>
            )}
        </>
    );
}

function why(keptFor: KeptFor): string {
    return keptForWords[keptFor];
}

function files(count: number): string {
    return count === 1 ? "1 file" : `${count} files`;
}

const kinds: { kind: BucketKind; label: string; meaning: string }[] = [
    { kind: "r2", label: "Cloudflare R2", meaning: "A bucket in your Cloudflare account. Downloads from it cost nothing." },
    { kind: "s3", label: "Another S3-compatible store", meaning: "MinIO on your own machine or network, or any store with an S3 API." },
];

function ConnectForm({ pool, onConnected }: { pool: Pool; onConnected: (store: PoolStore) => Promise<void> }) {
    const [form, setForm] = useState<BucketForm>(emptyBucketForm);
    const set = (change: Partial<BucketForm>) => setForm((current) => ({ ...current, ...change }));
    const request = connectRequest(form);
    const connect = useAction(async () => {
        const made = await api.connectStore(pool.id, request!);
        setForm(emptyBucketForm);
        await onConnected(made);
    });
    const field = (name: Exclude<keyof BucketForm, "kind">, label: string, placeholder: string, extra: { secret?: boolean; hint?: string } = {}) => (
        <>
            <label for={`store-${name}`}>{label}</label>
            {extra.secret === true ? (
                <input id={`store-${name}`} type="password" autoComplete="off" value={form[name]} placeholder={placeholder} onInput={(event) => set({ [name]: (event.target as HTMLInputElement).value })} />
            ) : (
                <input id={`store-${name}`} type="text" autoComplete="off" spellcheck={false} value={form[name]} placeholder={placeholder} onInput={(event) => set({ [name]: (event.target as HTMLInputElement).value })} />
            )}
            {extra.hint !== undefined && <p class="muted small">{extra.hint}</p>}
        </>
    );

    return (
        <form
            class="card form"
            onSubmit={(event) => {
                event.preventDefault();
                if (request !== null) void connect.run();
            }}
        >
            <h2>Connect a bucket</h2>
            <fieldset class="choices">
                <legend>The store</legend>
                {kinds.map((entry) => (
                    <label key={entry.kind} class={entry.kind === form.kind ? "choice choice-current" : "choice"}>
                        <input type="radio" name="store-kind" value={entry.kind} checked={entry.kind === form.kind} onChange={() => set({ kind: entry.kind })} />
                        <span class="choice-label">{entry.label}</span>
                        <span class="muted small">{entry.meaning}</span>
                    </label>
                ))}
            </fieldset>
            {form.kind === "r2" ? (
                <>
                    <ol class="muted small">
                        <li>In Cloudflare, under R2, create a bucket for {pool.name}.</li>
                        <li>
                            Open{" "}
                            <a href={r2TokensPage} target="_blank" rel="noreferrer">
                                R2's API tokens
                            </a>{" "}
                            and create one with <strong>Object Read &amp; Write</strong>, applied to that bucket only.
                        </li>
                        <li>Paste below the access key id and secret it shows once, and your account id, which R2's overview page shows.</li>
                    </ol>
                    {field("accountId", "Account id", "The 32 characters of your Cloudflare account's id", { hint: form.accountId.trim() === "" ? undefined : `The endpoint: ${r2Endpoint(form.accountId)}` })}
                </>
            ) : (
                <>
                    {field("endpoint", "Endpoint", "https://storage.example:9000", { hint: "The store's address alone, without the bucket: http:// does for a store on your own network." })}
                    {field("region", "Region", "auto", { hint: "Leave it empty unless the store asks for one, such as us-east-1." })}
                </>
            )}
            {field("bucket", "Bucket", "my-taivern-files")}
            {field("accessKeyId", "Access key id", "The token's access key id")}
            {field("secretAccessKey", "Secret access key", "The token's secret", { secret: true })}
            <ErrorNote error={connect.error} />
            <div class="form-actions">
                <button type="submit" class="button button-primary" disabled={connect.busy || request === null}>
                    {connect.busy ? "Checking the bucket…" : "Connect"}
                </button>
            </div>
        </form>
    );
}
