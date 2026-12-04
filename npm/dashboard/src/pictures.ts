// Telling a picture from other bytes. Files are stored by hash, without a type, so the dashboard looks at how they start.

/** The pictures a browser can show, by their first bytes. */
const pictures: { type: string; extension: string; matches: (head: Uint8Array) => boolean }[] = [
    { type: "image/png", extension: "png", matches: (head) => head[0] === 0x89 && head[1] === 0x50 && head[2] === 0x4e && head[3] === 0x47 },
    { type: "image/jpeg", extension: "jpg", matches: (head) => head[0] === 0xff && head[1] === 0xd8 && head[2] === 0xff },
    { type: "image/gif", extension: "gif", matches: (head) => head[0] === 0x47 && head[1] === 0x49 && head[2] === 0x46 },
    { type: "image/webp", extension: "webp", matches: (head) => text(head, 0, 4) === "RIFF" && text(head, 8, 12) === "WEBP" },
];

function text(head: Uint8Array, from: number, to: number): string {
    return String.fromCharCode(...head.slice(from, to));
}

export function pictureType(head: Uint8Array): { type: string; extension: string } | null {
    return pictures.find((picture) => picture.matches(head)) ?? null;
}
