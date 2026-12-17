// A picture for the tests to show: a PNG made here, the same every time, larger than the window so that it is fitted, and
// with a pattern that shows where it is zoomed and moved to.

import { crc32, deflateSync } from "node:zlib";

const width = 1600;
const height = 1200;
/** How far apart the grid's lines are, in the picture's pixels. */
const gridStep = 100;
/** The disc in the middle, its radius in the picture's pixels. */
const discRadius = 220;

function chunk(type: string, data: Buffer): Buffer {
    const length = Buffer.alloc(4);
    length.writeUInt32BE(data.length);
    const body = Buffer.concat([Buffer.from(type, "latin1"), data]);
    const crc = Buffer.alloc(4);
    crc.writeUInt32BE(crc32(body));
    return Buffer.concat([length, body, crc]);
}

function pixel(x: number, y: number): [number, number, number] {
    if (Math.hypot(x - width / 2, y - height / 2) < discRadius) return [240, 228, 205];
    const shade = x % gridStep < 3 || y % gridStep < 3 ? 0.45 : 1;
    return [Math.round((50 + (180 * x) / width) * shade), Math.round((70 + (140 * y) / height) * shade), Math.round(150 * shade)];
}

function png(): Buffer {
    const rows = Buffer.alloc((width * 3 + 1) * height);
    for (let y = 0; y < height; y++) {
        const row = y * (width * 3 + 1);
        for (let x = 0; x < width; x++) rows.set(pixel(x, y), row + 1 + x * 3);
    }
    const header = Buffer.alloc(13);
    header.writeUInt32BE(width, 0);
    header.writeUInt32BE(height, 4);
    header.set([8, 2, 0, 0, 0], 8);
    return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk("IHDR", header), chunk("IDAT", deflateSync(rows)), chunk("IEND", Buffer.alloc(0))]);
}

export const picture = png();
