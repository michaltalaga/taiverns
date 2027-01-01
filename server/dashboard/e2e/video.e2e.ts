// The film on a quest's page: it plays there, in the browser's own player, and is downloaded as the file it is.

import { readFile } from "node:fs/promises";
import { expect, type Page, test } from "@playwright/test";
import { openFilmQuest } from "./fake-server";
import { film, filmSeconds } from "./video";

const player = (page: Page) => page.getByRole("figure").locator("video");
const read = <K extends "duration" | "currentTime" | "ended" | "videoWidth">(page: Page, what: K) => player(page).evaluate((video, what) => (video as HTMLVideoElement)[what], what);

test("a film waits in a player, showing its first frame, and plays to its end once it is played", async ({ page }) => {
    await openFilmQuest(page);
    await expect.poll(() => read(page, "duration")).toBeCloseTo(filmSeconds, 1);
    expect([await read(page, "videoWidth"), await read(page, "currentTime")]).toEqual([320, 0]);
    await expect.poll(() => player(page).evaluate((video) => (video as HTMLVideoElement).readyState)).toBeGreaterThanOrEqual(HAVE_CURRENT_DATA);
    // The browser draws its player in its own time, a spinner first: what is around it is the page's.
    await expect(page.locator(".loot")).toHaveScreenshot("film.png", { mask: [player(page)] });

    await player(page).focus();
    await page.keyboard.press("Space");
    await expect.poll(() => read(page, "ended")).toBe(true);
});

test("a film is downloaded as an MP4, the bytes of the loot", async ({ page }) => {
    await openFilmQuest(page);
    const downloading = page.waitForEvent("download");
    await page.getByRole("figure").getByRole("link", { name: "Download" }).click();
    const download = await downloading;
    expect(download.suggestedFilename().endsWith(".mp4")).toBe(true);
    expect(await readFile(await download.path())).toEqual(film);
});

/** A video's `readyState` once the frame it is at can be drawn. */
const HAVE_CURRENT_DATA = 2;
