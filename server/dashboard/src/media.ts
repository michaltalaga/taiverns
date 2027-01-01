// Telling a picture or a sound from other bytes. Files are stored by hash, without a type, so the dashboard looks at how
// they start.

/** What a file is, and what shows it. */
export interface Media {
    type: string;
    extension: string;
    shownAs: "picture" | "sound";
}

/** What a browser can show or play, by its first bytes. */
const known: (Media & { matches: (head: Uint8Array) => boolean })[] = [
    { type: "image/png", extension: "png", shownAs: "picture", matches: (head) => head[0] === 0x89 && head[1] === 0x50 && head[2] === 0x4e && head[3] === 0x47 },
    { type: "image/jpeg", extension: "jpg", shownAs: "picture", matches: (head) => head[0] === 0xff && head[1] === 0xd8 && head[2] === 0xff },
    { type: "image/gif", extension: "gif", shownAs: "picture", matches: (head) => head[0] === 0x47 && head[1] === 0x49 && head[2] === 0x46 },
    { type: "image/webp", extension: "webp", shownAs: "picture", matches: (head) => isRiff(head, "WEBP") },
    { type: "audio/wav", extension: "wav", shownAs: "sound", matches: (head) => isRiff(head, "WAVE") },
];

/** How many of a file's first bytes tell what it is. */
export const mediaHeadSize = 12;

function text(head: Uint8Array, from: number, to: number): string {
    return String.fromCharCode(...head.slice(from, to));
}

/** Whether the file is a RIFF of a form: a container of several formats, each with a name of four letters. */
function isRiff(head: Uint8Array, form: string): boolean {
    return text(head, 0, 4) === "RIFF" && text(head, 8, 12) === form;
}

export function mediaOf(head: Uint8Array): Media | null {
    return known.find((media) => media.matches(head)) ?? null;
}
