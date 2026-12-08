// A tAIvern's store, for its owner: the bucket its files go to, connected here (CONTEXT.md, decision 36). Cloudflare has no
// way to grant another site a bucket by signing in, so the owner makes an API token for it in Cloudflare and pastes it
// here; the server checks it works before it keeps it, and never shows the secret again.

import type { Pool, PoolStore } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { type BucketForm, type BucketKind, connectRequest, emptyBucketForm, r2Endpoint, r2TokensPage } from "../buckets";
import { Empty, ErrorNote, Fact, Facts, Loading, Section } from "../components/ui";
import { when } from "../format";
import { useAction, useLoad } from "../hooks";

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
                </>
            )}
        </Section>
    );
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
