// SHA-256, fed a piece at a time, so that a model file of many GB is hashed without holding it in memory: the browser's
// own crypto.subtle.digest takes only the whole of it at once. Files are named by their sha256 everywhere (DESIGN.md,
// principle 3), so the dashboard hashes a file before it asks whether the tAIvern has it.

import type { Sha256 as Sha256Hex } from "@taiverns/shared";

// dprint-ignore: the 64 constants stay a table, 16 to a row.
const roundConstants = new Int32Array([
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5, 0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

const initialState = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19];

/** A SHA-256 being computed: `update` with each piece in order, then `digest` once. */
export class Sha256 {
    private readonly state = new Int32Array(initialState);
    private readonly block = new Uint8Array(64);
    private readonly words = new Int32Array(64);
    private blockLength = 0;
    private length = 0;
    private done = false;

    update(data: Uint8Array): this {
        if (this.done) throw new Error("This hash is already digested.");
        this.length += data.length;
        let offset = 0;
        if (this.blockLength > 0) {
            offset = Math.min(64 - this.blockLength, data.length);
            this.block.set(data.subarray(0, offset), this.blockLength);
            this.blockLength += offset;
            if (this.blockLength < 64) return this;
            this.compress(this.block, 0);
            this.blockLength = 0;
        }
        for (; data.length - offset >= 64; offset += 64) this.compress(data, offset);
        if (offset < data.length) {
            this.block.set(data.subarray(offset), 0);
            this.blockLength = data.length - offset;
        }
        return this;
    }

    /** The hash of everything given, as 64 lowercase hex digits. */
    digest(): Sha256Hex {
        const bits = this.length * 8;
        const padding = this.blockLength < 56 ? 56 - this.blockLength : 120 - this.blockLength;
        const tail = new Uint8Array(padding + 8);
        tail[0] = 0x80;
        const view = new DataView(tail.buffer);
        view.setUint32(padding, Math.floor(bits / 0x100000000));
        view.setUint32(padding + 4, bits >>> 0);
        this.update(tail);
        this.done = true;
        return Array.from(this.state, (word) => (word >>> 0).toString(16).padStart(8, "0")).join("");
    }

    private compress(data: Uint8Array, offset: number): void {
        const w = this.words;
        for (let i = 0; i < 16; i++) {
            const j = offset + i * 4;
            w[i] = (data[j]! << 24) | (data[j + 1]! << 16) | (data[j + 2]! << 8) | data[j + 3]!;
        }
        for (let i = 16; i < 64; i++) {
            const x = w[i - 15]!;
            const y = w[i - 2]!;
            const s0 = ((x >>> 7) | (x << 25)) ^ ((x >>> 18) | (x << 14)) ^ (x >>> 3);
            const s1 = ((y >>> 17) | (y << 15)) ^ ((y >>> 19) | (y << 13)) ^ (y >>> 10);
            w[i] = (w[i - 16]! + s0 + w[i - 7]! + s1) | 0;
        }
        const state = this.state;
        let a = state[0]!, b = state[1]!, c = state[2]!, d = state[3]!, e = state[4]!, f = state[5]!, g = state[6]!, h = state[7]!;
        for (let i = 0; i < 64; i++) {
            const s1 = ((e >>> 6) | (e << 26)) ^ ((e >>> 11) | (e << 21)) ^ ((e >>> 25) | (e << 7));
            const t1 = (h + s1 + ((e & f) ^ (~e & g)) + roundConstants[i]! + w[i]!) | 0;
            const s0 = ((a >>> 2) | (a << 30)) ^ ((a >>> 13) | (a << 19)) ^ ((a >>> 22) | (a << 10));
            const t2 = (s0 + ((a & b) ^ (a & c) ^ (b & c))) | 0;
            h = g;
            g = f;
            f = e;
            e = (d + t1) | 0;
            d = c;
            c = b;
            b = a;
            a = (t1 + t2) | 0;
        }
        state[0] = (state[0]! + a) | 0;
        state[1] = (state[1]! + b) | 0;
        state[2] = (state[2]! + c) | 0;
        state[3] = (state[3]! + d) | 0;
        state[4] = (state[4]! + e) | 0;
        state[5] = (state[5]! + f) | 0;
        state[6] = (state[6]! + g) | 0;
        state[7] = (state[7]! + h) | 0;
    }
}

/** How much of a file is read at a time. */
export const hashChunkBytes = 8 * 1024 * 1024;

/**
 * The sha256 of a file or any blob, read a chunk at a time; `progress` hears how many bytes are hashed after each. The
 * next chunk is read while one is hashed, so the disk and the hashing overlap.
 */
export async function hashBlob(blob: Blob, progress?: (hashedBytes: number) => void, signal?: AbortSignal, chunkBytes = hashChunkBytes): Promise<Sha256Hex> {
    const hash = new Sha256();
    const read = (offset: number) => blob.slice(offset, Math.min(offset + chunkBytes, blob.size)).arrayBuffer();
    let next = blob.size > 0 ? read(0) : null;
    for (let offset = 0; next !== null; offset += chunkBytes) {
        const chunk = new Uint8Array(await next);
        signal?.throwIfAborted();
        next = offset + chunkBytes < blob.size ? read(offset + chunkBytes) : null;
        hash.update(chunk);
        progress?.(offset + chunk.length);
    }
    return hash.digest();
}
