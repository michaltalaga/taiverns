// A film for the tests to play: a second of colours that move, as an MP4. Its picture is AV1 rather than the H.264 of a peon's
// films, which the tests' Chromium, built without it, can't play as people's browsers do.

import { readFileSync } from "node:fs";
import { join } from "node:path";

/** How long the film is, in seconds: short, for a test to see it to its end. */
export const filmSeconds = 1;

export const film = readFileSync(join(import.meta.dirname, "videos", "film.mp4"));
