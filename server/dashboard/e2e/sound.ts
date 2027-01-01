// Sounds for the tests to play, each a second of a quiet tone: a WAV made here, the same every time, and a file of each
// other format a peon writes, made by the peon's own code (Taiverns.Worker's SoundFormats) from a WAV like it.

import { readFileSync } from "node:fs";
import { join } from "node:path";

const sampleRate = 8_000;
/** How long each sound is, in seconds: short, for a test to hear it to its end. */
export const soundSeconds = 1;
const toneHz = 440;
const loudness = 3_000;
const bytesPerSample = 2;

function chunk(name: string, content: Buffer): Buffer {
    const size = Buffer.alloc(4);
    size.writeUInt32LE(content.length);
    return Buffer.concat([Buffer.from(name, "latin1"), size, content]);
}

function wav(): Buffer {
    const samples = Buffer.alloc(sampleRate * soundSeconds * bytesPerSample);
    for (let i = 0; i < samples.length / bytesPerSample; i++) samples.writeInt16LE(Math.round(loudness * Math.sin((2 * Math.PI * toneHz * i) / sampleRate)), i * bytesPerSample);
    const format = Buffer.alloc(16);
    format.writeUInt16LE(1, 0);
    format.writeUInt16LE(1, 2);
    format.writeUInt32LE(sampleRate, 4);
    format.writeUInt32LE(sampleRate * bytesPerSample, 8);
    format.writeUInt16LE(bytesPerSample, 12);
    format.writeUInt16LE(8 * bytesPerSample, 14);
    return chunk("RIFF", Buffer.concat([Buffer.from("WAVE", "latin1"), chunk("fmt ", format), chunk("data", samples)]));
}

/** Each sound by its format, which is the extension it is downloaded with. */
export const sounds: { format: string; bytes: Buffer }[] = [
    { format: "wav", bytes: wav() },
    ...["flac", "mp3", "opus"].map((format) => ({ format, bytes: readFileSync(join(import.meta.dirname, "sounds", `tone.${format}`)) })),
];
