// A model's file in the words of where it came from (src/model-updates.ts): its name there, its size, how far it is
// compressed, and its repository, with the day of the commit it was taken at; and, of a file to choose, whether it should
// fit the GPUs of the tAIvern's peons.

import type { ModelFile } from "@taiverns/shared";
import { bytes, day } from "../format";
import { commitKey } from "../hub-repos";
import { publicHub } from "../hub";
import { hubPlace, nameOf, precisionOf, precisionWords, shouldFit } from "../model-updates";
import { Chip } from "./ui";

/** How far a file is compressed, as its name says; nothing when it doesn't say. */
export function Quality({ path }: { path: string }) {
    const precision = precisionOf(path);
    return precision === null ? null : <span class="muted small">{precisionWords(precision)}</span>;
}

/** Whether a file should fit the most GPU memory a peon has; nothing while no peon has said. */
export function Fits({ size, vramGb }: { size: number; vramGb: number | null }) {
    const fits = shouldFit(size, vramGb);
    if (fits === null) return null;
    return fits ? <Chip tone="good" title="An estimate, from its size and the GPU memory your peons say they have.">should fit</Chip> : <Chip tone="waiting" title="An estimate, from its size and the GPU memory your peons say they have.">too big for {Math.round(vramGb!)} GB</Chip>;
}

/** A file of a version: what it is, and where it came from. `dates` are those of its repository's commits, where they are known; `unnamed`, what to call a file with no name. */
export function FileFacts({ file, dates, unnamed }: { file: ModelFile; dates?: ReadonlyMap<string, string>; unnamed: string }) {
    const name = nameOf(file);
    return (
        <>
            <span class="file-name">{name ?? unnamed}</span>
            <span class="muted small">{bytes(file.size)}</span>
            {name !== null && <Quality path={name} />}
            <FileWhere file={file} dates={dates} />
        </>
    );
}

function FileWhere({ file, dates }: { file: ModelFile; dates?: ReadonlyMap<string, string> }) {
    if (file.url === null) return <span class="muted small">in this tAIvern's store</span>;
    const place = hubPlace(file.url);
    const made = place === null ? undefined : dates?.get(commitKey(place));
    return (
        <span class="muted small">
            from{" "}
            <a href={place === null ? file.url : `${publicHub}${place.repo}/tree/${place.commit}`} target="_blank" rel="noreferrer" title={file.url}>
                {place === null ? hostOf(file.url) : place.repo}
            </a>
            {made !== undefined && <>, {day(made)}</>}
        </span>
    );
}

function hostOf(url: string): string {
    try {
        return new URL(url).host;
    } catch {
        return "its URL";
    }
}
