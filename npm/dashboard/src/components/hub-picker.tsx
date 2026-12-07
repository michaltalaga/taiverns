// Picking a model version's files on the Hugging Face hub: read a repository at a revision, pinned to its commit, and add
// its files by their hashes, as `taiverns model add-hf` does. The browser asks the hub itself; a token, for gated and
// private repositories, stays in this page and goes only to the hub.

import type { Sha256 } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { bytes, shortId } from "../format";
import { useAction } from "../hooks";
import { fileSha256, fileUrl, type HubFile, type HubModel, parseRepo, readModel } from "../hub";
import { ErrorNote } from "./ui";

const fetcher = (url: string, init: RequestInit) => fetch(url, init);

/** Files beyond this many get a box to find one by its path. */
const filterAbove = 12;

export function HubPicker({ onAdd, onClose, onForm }: { onAdd: (model: HubModel, file: HubFile, sha256: Sha256) => void; onClose: () => void; onForm: (url: string) => boolean }) {
    const [typed, setTyped] = useState("");
    const [revision, setRevision] = useState("");
    const [token, setToken] = useState("");
    const [filter, setFilter] = useState("");
    const [model, setModel] = useState<HubModel | null>(null);
    const [adding, setAdding] = useState<HubFile | null>(null);
    const read = useAction(async () => {
        const named = parseRepo(typed);
        if (named === null) throw new Error("Name a repository as my-org/my-model, or paste the address of its page on huggingface.co.");
        const at = revision.trim() !== "" ? revision.trim() : (named.revision ?? "main");
        setModel(null);
        setFilter("");
        setModel(await readModel(fetcher, named.repo, at, token));
    });
    const add = useAction(async (file: HubFile) => {
        setAdding(file);
        try {
            onAdd(model!, file, await fileSha256(fetcher, model!, file, token));
        } finally {
            setAdding(null);
        }
    });
    const shown = model === null ? [] : model.files.filter((file) => file.path.toLowerCase().includes(filter.trim().toLowerCase()));

    return (
        <div class="card hub-picker">
            <header class="hub-picker-header">
                <h3>From Hugging Face</h3>
                <button type="button" class="button button-small" onClick={onClose}>
                    Close
                </button>
            </header>
            <p class="muted small">Peons download these files from the hub, so nothing goes up to this tAIvern's store. Their hashes come from the hub, without downloading the weights; the version keeps the commit, so the files never change under it.</p>
            <div class="hub-fields">
                <div>
                    <label for="hub-repo">Repository</label>
                    <input id="hub-repo" type="text" autoComplete="off" spellcheck={false} value={typed} placeholder="my-org/my-image-model, or its page's address" onInput={(event) => setTyped((event.target as HTMLInputElement).value)} onKeyDown={(event) => event.key === "Enter" && (event.preventDefault(), void read.run())} />
                </div>
                <div>
                    <label for="hub-revision">Revision</label>
                    <input id="hub-revision" type="text" autoComplete="off" spellcheck={false} value={revision} placeholder="main" onInput={(event) => setRevision((event.target as HTMLInputElement).value)} onKeyDown={(event) => event.key === "Enter" && (event.preventDefault(), void read.run())} />
                </div>
            </div>
            <details class="hub-token">
                <summary>A gated or private repository?</summary>
                <div class="details-fields">
                    <label for="hub-token">Hugging Face token</label>
                    <input id="hub-token" type="password" autoComplete="off" value={token} placeholder="hf_…, with read access" onInput={(event) => setToken((event.target as HTMLInputElement).value)} />
                    <p class="muted small">It is sent to the hub alone, and kept only while this form is open. Peons need a token of their own for such files, in HF_TOKEN.</p>
                </div>
            </details>
            <div class="form-actions">
                <button type="button" class="button" disabled={read.busy || typed.trim() === ""} onClick={() => void read.run()}>
                    {read.busy ? "Reading…" : "Read its files"}
                </button>
            </div>
            <ErrorNote error={read.error} />
            {model !== null && (
                <>
                    <p class="hub-model small">
                        <strong>{model.repo}</strong> at {model.revision}
                        {model.revision !== model.commit && <> (commit <code title={model.commit}>{shortId(model.commit)}</code>)</>}
                        {model.licence !== null && <> · licence {model.licence}</>}
                    </p>
                    {model.gated && <p class="callout callout-warning small">The hub asks people to accept its terms before they download it: peons need a Hugging Face token that can read it, in HF_TOKEN.</p>}
                    {model.files.length > filterAbove && <input type="search" class="hub-filter" aria-label="Find a file" value={filter} placeholder={`Find among ${model.files.length} files`} onInput={(event) => setFilter((event.target as HTMLInputElement).value)} />}
                    <ErrorNote error={add.error} />
                    <ul class="hub-files">
                        {shown.map((file) => (
                            <li key={file.path}>
                                <span class="hub-file-path">{file.path}</span>
                                <span class="muted small">
                                    {bytes(file.size)}
                                    {file.sha256 === null && " · in Git: downloaded to hash it"}
                                </span>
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
                </>
            )}
        </div>
    );
}
