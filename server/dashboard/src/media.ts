// Telling a picture, a sound or a video from other bytes. Files are stored by hash, without a type, so the dashboard looks at how
// they start.

/** What a file is, and what shows it. */
export interface Media {
    type: string;
    extension: string;
    shownAs: "picture" | "sound" | "video";
}

/** What a browser can show or play, by its first bytes. */
const known: (Media & { matches: (head: Uint8Array) => boolean })[] = [
    { type: "image/png", extension: "png", shownAs: "picture", matches: (head) => head[0] === 0x89 && head[1] === 0x50 && head[2] === 0x4e && head[3] === 0x47 },
    { type: "image/jpeg", extension: "jpg", shownAs: "picture", matches: (head) => head[0] === 0xff && head[1] === 0xd8 && head[2] === 0xff },
    { type: "image/gif", extension: "gif", shownAs: "picture", matches: (head) => head[0] === 0x47 && head[1] === 0x49 && head[2] === 0x46 },
    { type: "image/webp", extension: "webp", shownAs: "picture", matches: (head) => isRiff(head, "WEBP") },
    { type: "audio/wav", extension: "wav", shownAs: "sound", matches: (head) => isRiff(head, "WAVE") },
    { type: "audio/flac", extension: "flac", shownAs: "sound", matches: (head) => text(head, 0, 4) === "fLaC" },
    { type: "audio/mpeg", extension: "mp3", shownAs: "sound", matches: isMp3 },
    { type: "audio/ogg", extension: "opus", shownAs: "sound", matches: (head) => text(head, 0, 4) === "OggS" && text(head, 4, head.length).includes("OpusHead") },
    { type: "video/mp4", extension: "mp4", shownAs: "video", matches: (head) => text(head, 4, 8) === "ftyp" },
];

/** How many of a file's first bytes tell what it is: Opus's tell it last, past its first Ogg page's header. */
export const mediaHeadSize = 36;

function text(head: Uint8Array, from: number, to: number): string {
    return String.fromCharCode(...head.slice(from, to));
}

/** Whether the file is a RIFF of a form: a container of several formats, each with a name of four letters. */
function isRiff(head: Uint8Array, form: string): boolean {
    return text(head, 0, 4) === "RIFF" && text(head, 8, 12) === form;
}

/** Whether the file begins as an MP3 does: with its tags, or with a frame, eleven bits set and its layer, the third. */
function isMp3(head: Uint8Array): boolean {
    return text(head, 0, 3) === "ID3" || (head[0] === 0xff && ((head[1] ?? 0) & 0xe6) === 0xe2);
}

export function mediaOf(head: Uint8Array): Media | null {
    return known.find((media) => media.matches(head)) ?? null;
}
