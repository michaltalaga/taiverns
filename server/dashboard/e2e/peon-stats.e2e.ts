// A peon's name opens its stats, the tAIvern's Stats tab narrowed to it, wherever the dashboard shows one: on its card,
// in a quest's row (rather than the quest's page) and on a quest's page. The tab's address says what it is narrowed to.

import { expect, type Page, test } from "@playwright/test";
import { history, machines, openHistory, openPeons, openQuest, openStats, peon, tallies } from "./fake-server";

const peonId = (name: string) => machines.find((machine) => machine.key.name === name)!.key.id;
const narrowed = (page: Page) => page.locator(".stats-narrowed");
const runs = (page: Page) => page.locator(".tile").filter({ has: page.locator(".tile-label", { hasText: "Runs" }) }).locator(".tile-value");
const theirRuns = (name: string) => tallies.filter((tally) => tally.worker === peonId(name) && tally.day >= "2026-11-02").reduce((sum, tally) => sum + tally.attempts, 0);

/** The page shows the stats of the peon of `name` alone. */
async function showsStatsOf(page: Page, name: string): Promise<void> {
    await expect(page).toHaveURL(new RegExp(`#/pools/[^/]+/stats/worker/${peonId(name)}$`));
    await expect(narrowed(page)).toHaveText(new RegExp(name));
    await expect(runs(page)).toHaveText(String(theirRuns(name)));
}

test("a peon's card opens its stats by its name", async ({ page }) => {
    await openPeons(page);
    await page.locator(".worker-grid .worker h3").filter({ hasText: "twin-peon" }).getByRole("link").click();
    await showsStatsOf(page, "twin-peon");
});

test("a quest's peon opens its stats from the quest's row, not the quest", async ({ page }) => {
    await openHistory(page);
    const row = page.locator(".job-row").filter({ has: page.locator(".pill-peon", { hasText: "big-peon" }) }).first();
    await row.locator(".pill-peon").click();
    await showsStatsOf(page, "big-peon");
    // The way back is the history it came from.
    await page.goBack();
    await expect(page.locator(".job-row")).toHaveCount(history.length);
});

test("a quest's page opens the stats of the peon that ran it", async ({ page }) => {
    await openQuest(page);
    await page.locator(".page-header .pill-peon").click();
    await showsStatsOf(page, peon.name);
});

test("the Stats tab keeps what it is narrowed to in its address, and widens again with the browser's back", async ({ page }) => {
    await openStats(page);
    await page.getByRole("button", { name: "By peon", exact: true }).click();
    await page.getByRole("button", { name: "my-peon", exact: true }).click();
    await showsStatsOf(page, "my-peon");
    await page.goBack();
    await expect(narrowed(page)).toHaveCount(0);
});
