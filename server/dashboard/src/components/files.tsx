// A tAIvern's files, by hash: shown as a picture or played as a sound or a video when they are one, and offered for download. The server reads files
// only with a key, so the dashboard fetches the bytes and hands the browser a local link to them. A file that went
// directly between quest giver and peon isn't in the tAIvern's store, and only its hash is shown. A todo's input and
// output are JSON documents that travel as files (CONTEXT.md, decision 55): shown as JSON when the store holds them.
// A click on a picture opens it large, over the page; a Ctrl-click (Cmd on a Mac) opens it in a new tab.

import type { JsonFile } from "@taiverns/shared";
import { useEffect, useState } from "preact/hooks";
import { ApiError, api } from "../api";
import { bytes, shortId } from "../format";
import { type Media, mediaHeadSize, mediaOf } from "../media";
import { opensHere } from "../zoom";
import { Lightbox } from "./lightbox";
import { JsonView } from "./ui";

interface Loaded {
    url: string;
    size: number;
    media: Media | null;
}

/** The largest picture the dashboard shows by itself. A sound or a video has no such limit: it is read only as it is played. */
const pictureLimit = 25 * 1000 * 1000;

export function FileView({ poolId, sha256, label }: { poolId: string; sha256: string; label: string }) {
    const [loaded, setLoaded] = useState<Loaded | null>(null);
    const [error, setError] = useState<string | null>(null);
    const [elsewhere, setElsewhere] = useState(false);
    const [deleted, setDeleted] = useState(false);

    useEffect(() => {
        let url: string | null = null;
        let gone = false;
        void (async () => {
            try {
                const blob = await api.file(poolId, sha256);
                const media = mediaOf(new Uint8Array(await blob.slice(0, mediaHeadSize).arrayBuffer()));
                url = URL.createObjectURL(media === null ? blob : new Blob([blob], { type: media.type }));
                if (gone) URL.revokeObjectURL(url);
                else setLoaded({ url, size: blob.size, media });
            } catch (failure) {
                if (gone) return;
                if (failure instanceof ApiError && failure.status === 404) setElsewhere(true);
                else if (failure instanceof ApiError && failure.code === "gone") setDeleted(true);
                else setError(failure instanceof Error ? failure.message : String(failure));
            }
        })();
        return () => {
            gone = true;
            if (url !== null) URL.revokeObjectURL(url);
        };
    }, [poolId, sha256]);

    const name = `${shortId(sha256)}.${loaded?.media?.extension ?? "bin"}`;
    return (
        <figure class="file">
            {loaded?.media?.shownAs === "picture" && loaded.size <= pictureLimit && <Picture url={loaded.url} label={label} />}
            {loaded?.media?.shownAs === "video" && <video controls preload="metadata" src={loaded.url} aria-label={label} />}
            {loaded?.media?.shownAs === "sound" && <audio controls src={loaded.url} aria-label={label} />}
            <figcaption>
                <code title={sha256}>{shortId(sha256)}</code>
                {loaded !== null && <span class="muted">{bytes(loaded.size)}</span>}
                {loaded !== null && (
                    <a class="button button-small" href={loaded.url} download={name}>
                        Download
                    </a>
                )}
                {loaded === null && error === null && !elsewhere && !deleted && <span class="muted">loading…</span>}
                {elsewhere && <span class="muted">not in this tAIvern's store: it went directly between quest giver and peon</span>}
                {deleted && <span class="muted">{deletedWords}</span>}
                {error !== null && <span class="error-text">{error}</span>}
            </figcaption>
        </figure>
    );
}

/** A picture, which a click opens large. */
function Picture({ url, label }: { url: string; label: string }) {
    const [viewing, setViewing] = useState(false);
    return (
        <>
            <a
                href={url}
                target="_blank"
                rel="noreferrer"
                onClick={(event) => {
                    if (!opensHere(event)) return;
                    event.preventDefault();
                    setViewing(true);
                }}
            >
                <img src={url} alt={label} loading="lazy" />
            </a>
            {viewing && <Lightbox src={url} label={label} onClose={() => setViewing(false)} />}
        </>
    );
}

/** What a file the tAIvern's bucket deleted, its time over, shows in its place. */
const deletedWords = "deleted from this tAIvern's store, its time over: the quest keeps its hash, but can't be replayed from the store";

/** A JSON document by hash: read from the tAIvern's store and shown, when the store holds it. */
export function DocumentView({ poolId, document, label }: { poolId: string; document: JsonFile; label: string }) {
    const [value, setValue] = useState<{ json: unknown } | null>(null);
    const [error, setError] = useState<string | null>(null);
    const [elsewhere, setElsewhere] = useState(false);
    const [deleted, setDeleted] = useState(false);

    useEffect(() => {
        let gone = false;
        void (async () => {
            try {
                const json: unknown = JSON.parse(await (await api.file(poolId, document.sha256)).text());
                if (!gone) setValue({ json });
            } catch (failure) {
                if (gone) return;
                if (failure instanceof ApiError && failure.status === 404) setElsewhere(true);
                else if (failure instanceof ApiError && failure.code === "gone") setDeleted(true);
                else setError(failure instanceof Error ? failure.message : String(failure));
            }
        })();
        return () => {
            gone = true;
        };
    }, [poolId, document.sha256]);

    if (value !== null) return <JsonView value={value.json} label={label} />;
    return (
        <p class="small">
            <code title={document.sha256}>{shortId(document.sha256)}</code> <span class="muted">{bytes(document.size)} of JSON</span> {value === null && error === null && !elsewhere && !deleted && <span class="muted">loading…</span>}
            {elsewhere && <span class="muted">not in this tAIvern's store: it went directly between quest giver and peon</span>}
            {deleted && <span class="muted">{deletedWords}</span>}
            {error !== null && <span class="error-text">{error}</span>}
        </p>
    );
}

export function FileList({ poolId, files, label }: { poolId: string; files: readonly string[]; label: string }) {
    if (files.length === 0) return null;
    return (
        <div class="files">
            {files.map((sha256, index) => <FileView key={sha256} poolId={poolId} sha256={sha256} label={`${label} ${index + 1}`} />)}
        </div>
    );
}
