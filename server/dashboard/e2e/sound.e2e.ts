// The sounds on a quest's page, one in each format a peon writes: each plays there, in the browser's own player, and is
// downloaded as the file it is.

import { readFile } from "node:fs/promises";
import { expect, type Locator, test } from "@playwright/test";
import { openSoundQuest } from "./fake-server";
import { sounds, soundSeconds } from "./sound";

const player = (figure: Locator) => figure.locator("audio");
const read = <K extends "duration" | "currentTime" | "ended">(figure: Locator, what: K) => player(figure).evaluate((audio, what) => (audio as HTMLAudioElement)[what], what);

test("each sound waits in a player of its own", async ({ page }) => {
    await openSoundQuest(page);
    const figures = page.getByRole("figure");
    await expect(figures.locator("audio")).toHaveCount(sounds.length);
    for (const figure of await figures.all()) await expect.poll(() => read(figure, "duration")).toBeCloseTo(soundSeconds, 1);
    await expect(page.locator(".loot")).toHaveScreenshot("sounds.png");
});

for (const [index, { format, bytes }] of sounds.entries()) {
    test(`a sound in ${format} plays to its end once it is played`, async ({ page }) => {
        await openSoundQuest(page);
        const figure = page.getByRole("figure").nth(index);
        await expect.poll(() => read(figure, "duration")).toBeCloseTo(soundSeconds, 1);
        expect(await read(figure, "currentTime")).toBe(0);

        // The browser's own play button is at the player's left.
        const { height } = (await player(figure).boundingBox())!;
        await player(figure).click({ position: { x: height / 2, y: height / 2 } });
        await expect.poll(() => read(figure, "ended")).toBe(true);
    });

    test(`a sound in ${format} is downloaded as that, the bytes of the loot`, async ({ page }) => {
        await openSoundQuest(page);
        const downloading = page.waitForEvent("download");
        await page.getByRole("figure").nth(index).getByRole("link", { name: "Download" }).click();
        const download = await downloading;
        expect(download.suggestedFilename().endsWith(`.${format}`)).toBe(true);
        expect(await readFile(await download.path())).toEqual(bytes);
    });
}
