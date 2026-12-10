// Reading a model on the Hugging Face hub for the form that adds one: its address as pasted, read at a revision pinned to
// its commit, as `taiverns model add-hf` reads it; and a repository's files, to add one by hand. The browser asks the hub
// itself; a token, for gated and private repositories, stays in this page and goes only to the hub.

import { useState } from "preact/hooks";
import { bytes } from "../format";
import { useAction } from "../hooks";
import { fileUrl, type HubFile, type HubModel, inFolder, parseRepo, publicHub, readModel } from "../hub";
import { ErrorNote } from "./ui";

export const fetcher = (url: string, init: RequestInit) => fetch(url, init);

/** Files beyond this many get a box to find one by its path. */
const filterAbove = 12;

/** A box for a model's address on the hub, which reads the repository and hands it on with the token that read it. */
export function HubReader({ id, label, onRead, autoFocus = false }: { id: string; label: string; onRead: (model: HubModel, token: string) => void; autoFocus?: boolean }) {
    const [typed, setTyped] = useState("");
    const [revision, setRevision] = useState("");
    const [token, setToken] = useState("");
    const read = useAction(async () => {
        const named = parseRepo(typed);
        if (named === null) throw new Error(`That isn't the address of a model on Hugging Face. Paste one such as ${publicHub}my-org/my-image-model, or write my-org/my-image-model.`);
        const at = revision.trim() !== "" ? revision.trim() : (named.revision ?? "main");
        const model = await readModel(fetcher, named.repo, at, token);
        onRead(named.folder === null ? model : inFolder(model, named.folder), token);
    });
    const enter = (event: KeyboardEvent) => {
        if (event.key !== "Enter") return;
        event.preventDefault();
        void read.run();
    };
    return (
        <div class="hub-reader">
            <label for={id}>{label}</label>
            <div class="input-row">
                <input id={id} type="text" autoComplete="off" spellcheck={false} value={typed} placeholder={`${publicHub}my-org/my-image-model`} autoFocus={autoFocus} onInput={(event) => setTyped((event.target as HTMLInputElement).value)} onKeyDown={enter} />
                <button type="button" class="button button-primary" disabled={read.busy || typed.trim() === ""} onClick={() => void read.run()}>
                    {read.busy ? "Reading…" : "Read it"}
                </button>
            </div>
            <ErrorNote error={read.error} />
            <details class="hub-token">
                <summary>A private or gated model, or another branch?</summary>
                <div class="details-fields">
                    <label for={`${id}-token`}>Hugging Face token</label>
                    <input id={`${id}-token`} type="password" autoComplete="off" value={token} placeholder="hf_…, with read access" onInput={(event) => setToken((event.target as HTMLInputElement).value)} onKeyDown={enter} />
                    <p class="muted small field-note">It goes to Hugging Face alone, and is kept only while this form is open. Peons need a token of their own for such a model, in HF_TOKEN.</p>
                    <label for={`${id}-revision`}>Branch, tag or commit</label>
                    <input id={`${id}-revision`} type="text" autoComplete="off" spellcheck={false} value={revision} placeholder="main" onInput={(event) => setRevision((event.target as HTMLInputElement).value)} onKeyDown={enter} />
                </div>
            </details>
        </div>
    );
}

/** A repository's files, to add one by hand: those the form didn't pick, or all of them. */
export function HubFiles({ model, open, onAdd, onForm }: { model: HubModel; open: boolean; onAdd: (file: HubFile) => Promise<void>; onForm: (url: string) => boolean }) {
    const [filter, setFilter] = useState("");
    const [adding, setAdding] = useState<HubFile | null>(null);
    const add = useAction(async (file: HubFile) => {
        setAdding(file);
        try {
            await onAdd(file);
        } finally {
            setAdding(null);
        }
    });
    const shown = model.files.filter((file) => file.path.toLowerCase().includes(filter.trim().toLowerCase()));
    return (
        <details class="hub-files-list" open={open || undefined}>
            <summary>
                All {model.files.length === 1 ? "1 file" : `${model.files.length} files`} in {model.folder === undefined ? model.repo : `${model.repo}/${model.folder}`}
            </summary>
            {model.files.length > filterAbove && <input type="search" class="hub-filter" aria-label="Find a file" value={filter} placeholder={`Find among ${model.files.length} files`} onInput={(event) => setFilter((event.target as HTMLInputElement).value)} />}
            <ErrorNote error={add.error} />
            <ul class="hub-files">
                {shown.map((file) => (
                    <li key={file.path}>
                        <span class="hub-file-path">{file.path}</span>
                        <span class="muted small">{bytes(file.size)}</span>
                        {onForm(fileUrl(model, file.path)) ? (
                            <span class="muted small">on the form</span>
                        ) : (
                            <button type="button" class="button button-small" disabled={add.busy} onClick={() => void add.run(file)}>
                                {adding === file ? "Adding…" : "Add"}
                            </button>
                        )}
                    </li>
                ))}
            </ul>
            {shown.length === 0 && <p class="muted small">{model.files.length === 0 ? "The repository holds no files." : "No file's path has that in it."}</p>}
        </details>
    );
}
