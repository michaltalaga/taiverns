// A sound on a quest's page: it plays there, in the browser's own player, and is downloaded as the WAV it is.

import { readFile } from "node:fs/promises";
import { expect, type Locator, test } from "@playwright/test";
import { openSoundQuest } from "./fake-server";
import { sound, soundSeconds } from "./sound";

const player = (figure: Locator) => figure.locator("audio");
const read = <K extends "duration" | "currentTime" | "ended">(figure: Locator, what: K) => player(figure).evaluate((audio, what) => (audio as HTMLAudioElement)[what], what);

test("a sound waits in a player until it is played, and plays to its end", async ({ page }) => {
    await openSoundQuest(page);
    const figure = page.getByRole("figure");
    await expect(player(figure)).toBeVisible();
    await expect.poll(() => read(figure, "duration")).toBeCloseTo(soundSeconds, 1);
    expect(await read(figure, "currentTime")).toBe(0);
    await expect(figure).toHaveScreenshot("sound.png");

    // The browser's own play button is at the player's left.
    const { height } = (await player(figure).boundingBox())!;
    await player(figure).click({ position: { x: height / 2, y: height / 2 } });
    await expect.poll(() => read(figure, "ended")).toBe(true);
});

test("a sound is downloaded as a WAV, the bytes of the loot", async ({ page }) => {
    await openSoundQuest(page);
    const downloading = page.waitForEvent("download");
    await page.getByRole("figure").getByRole("link", { name: "Download" }).click();
    const download = await downloading;
    expect(download.suggestedFilename()).toMatch(/\.wav$/);
    expect(await readFile(await download.path())).toEqual(sound);
});
