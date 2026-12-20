// A tAIvern's peons, on its Peons tab: the most powerful first, and in the same order however their work changes, so that
// a card stays where it was from one refresh of the board to the next.

import { expect, type Page, test } from "@playwright/test";
import { machines, openPeons } from "./fake-server";

// Tall enough that the whole grid of cards is in view, under the page's header, for its screenshot.
test.use({ viewport: { width: 1280, height: 1600 } });

const cards = (page: Page) => page.locator(".worker-grid .worker");
const names = (page: Page) => cards(page).locator("h3").allTextContents();
const statuses = (page: Page) => cards(page).locator(".status").allTextContents();

test("shows the peons with the most GPU memory first, the offline ones last, and keeps that order as they take turns at quests", async ({ page }) => {
    const peons = await openPeons(page);
    const connected = machines.map((machine) => machine.key.name);
    await expect(cards(page)).toHaveCount(connected.length + 1);
    const shown = await names(page);
    expect(shown.slice(0, connected.length)).toEqual(connected);
    await expect(page.locator(".worker-grid")).toHaveScreenshot("peons.png");

    const before = await statuses(page);
    peons.takeTurns();
    await expect.poll(() => statuses(page)).not.toEqual(before);
    expect(await names(page)).toEqual(shown);
});
