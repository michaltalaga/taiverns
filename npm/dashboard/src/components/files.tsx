// A tAIvern's files, by hash: shown as a picture when they are one, and offered for download. The server reads files
// only with a key, so the dashboard fetches the bytes and hands the browser a local link to them.

import { useEffect, useState } from "preact/hooks";
import { api } from "../api";
import { bytes, shortId } from "../format";
import { pictureType } from "../pictures";

interface Loaded {
    url: string;
    size: number;
    picture: { type: string; extension: string } | null;
}

/** The most the dashboard fetches to show one file. */
const showLimit = 25 * 1000 * 1000;

export function FileView({ poolId, sha256, label }: { poolId: string; sha256: string; label: string }) {
    const [loaded, setLoaded] = useState<Loaded | null>(null);
    const [error, setError] = useState<string | null>(null);

    useEffect(() => {
        let url: string | null = null;
        let gone = false;
        (async () => {
            try {
                const blob = await api.file(poolId, sha256);
                const picture = pictureType(new Uint8Array(await blob.slice(0, 16).arrayBuffer()));
                url = URL.createObjectURL(picture === null ? blob : new Blob([blob], { type: picture.type }));
                if (gone) URL.revokeObjectURL(url);
                else setLoaded({ url, size: blob.size, picture: blob.size <= showLimit ? picture : null });
            } catch (failure) {
                if (!gone) setError(failure instanceof Error ? failure.message : String(failure));
            }
        })();
        return () => {
            gone = true;
            if (url !== null) URL.revokeObjectURL(url);
        };
    }, [poolId, sha256]);

    const name = `${shortId(sha256)}.${loaded?.picture?.extension ?? "bin"}`;
    return (
        <figure class="file">
            {loaded?.picture != null && (
                <a href={loaded.url} target="_blank" rel="noreferrer">
                    <img src={loaded.url} alt={label} loading="lazy" />
                </a>
            )}
            <figcaption>
                <code title={sha256}>{shortId(sha256)}</code>
                {loaded !== null && <span class="muted">{bytes(loaded.size)}</span>}
                {loaded !== null && (
                    <a class="button button-small" href={loaded.url} download={name}>
                        Download
                    </a>
                )}
                {loaded === null && error === null && <span class="muted">loading…</span>}
                {error !== null && <span class="error-text">{error}</span>}
            </figcaption>
        </figure>
    );
}

export function FileList({ poolId, files, label }: { poolId: string; files: readonly string[]; label: string }) {
    if (files.length === 0) return null;
    return (
        <div class="files">
            {files.map((sha256, index) => (
                <FileView key={sha256} poolId={poolId} sha256={sha256} label={`${label} ${index + 1}`} />
            ))}
        </div>
    );
}
