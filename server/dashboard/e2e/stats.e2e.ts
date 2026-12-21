// A tAIvern's Stats tab: the runs of the span chosen added up and shown day by day, broken down by kind, model, peon or
// quest giver, narrowed to a row with a click, and the average run of each kind on each peon compared.

import { expect, type Page, test } from "@playwright/test";
import type { StatsTally } from "@taiverns/shared";
import { machines, openStats, tallies, today } from "./fake-server";

const daysBefore = (days: number) => new Date(Date.parse(`${today}T00:00:00Z`) - days * 24 * 60 * 60 * 1000).toISOString().slice(0, 10);

/** The tallies of the last so many days, today among them. */
const lastDays = (days: number) => tallies.filter((tally) => tally.day >= daysBefore(days - 1));

const runs = (of: readonly StatsTally[]) => of.reduce((sum, tally) => sum + tally.attempts, 0);
const done = (of: readonly StatsTally[]) => runs(of.filter((tally) => tally.outcome === "succeeded"));

const tile = (page: Page, label: string) => page.locator(".tile").filter({ has: page.locator(".tile-label", { hasText: label }) }).locator(".tile-value");
const bars = (page: Page) => page.locator(".stats-day");
const breakdownRows = (page: Page) => page.locator(".stats-table:not(.stats-matrix) tbody tr");
const peonId = (name: string) => machines.find((machine) => machine.key.name === name)!.key.id;

test("adds up the runs of the last 30 days, and shows each day", async ({ page }) => {
    // Tall enough for the whole tab, which the page's header would cover in part if the screenshot scrolled.
    await page.setViewportSize({ width: 1280, height: 1400 });
    await openStats(page);
    const shown = lastDays(30);
    await expect(tile(page, "Runs")).toHaveText(String(runs(shown)));
    await expect(tile(page, "Done")).toHaveText(String(done(shown)));
    await expect(bars(page)).toHaveCount(30);
    // Each day's bar says in words what ran that day.
    await expect(bars(page).last()).toHaveAttribute("aria-label", new RegExp(`${runs(shown.filter((tally) => tally.day === today))} runs`));
    await page.mouse.move(0, 0);
    await expect(page.locator(".stats")).toHaveScreenshot("stats.png");
});

test("asks for the span chosen, and adds up only its runs", async ({ page }) => {
    await openStats(page);
    await expect(tile(page, "Runs")).toHaveText(String(runs(lastDays(30))));

    const week = page.waitForRequest((request) => request.url().includes("/stats"));
    await page.getByRole("button", { name: "7 days", exact: true }).click();
    expect(new URL((await week).url()).searchParams.get("since")).toBe(daysBefore(6));
    await expect(tile(page, "Runs")).toHaveText(String(runs(lastDays(7))));
    await expect(bars(page)).toHaveCount(7);

    const all = page.waitForRequest((request) => request.url().includes("/stats"));
    await page.getByRole("button", { name: "All time", exact: true }).click();
    expect(new URL((await all).url()).searchParams.has("since")).toBe(false);
    await expect(tile(page, "Runs")).toHaveText(String(runs(tallies)));
    // From the first day with a run to today.
    await expect(bars(page)).toHaveCount(61);
});

test("breaks down by peon, and narrows everything to the peon clicked until it is cleared", async ({ page }) => {
    await openStats(page);
    const shown = lastDays(30);
    await page.getByRole("button", { name: "By peon", exact: true }).click();
    const peons = new Set(shown.map((tally) => tally.worker));
    await expect(breakdownRows(page)).toHaveCount(peons.size);
    // The busiest peon first: big-peon ran the meshes.
    await expect(breakdownRows(page).first().locator("th")).toHaveText("big-peon");

    await page.getByRole("button", { name: "my-peon", exact: true }).click();
    const mine = shown.filter((tally) => tally.worker === peonId("my-peon"));
    await expect(page.locator(".stats-narrowed")).toContainText("my-peon");
    await expect(tile(page, "Runs")).toHaveText(String(runs(mine)));
    // The breakdown moves on to the kinds my-peon ran.
    await expect(breakdownRows(page).locator("th")).toHaveText(["image.generate", "mesh.generate"]);
    await expect(page.locator(".stats-table:not(.stats-matrix) thead th").first()).toHaveText("Kind");

    await page.getByRole("button", { name: "Show every peon" }).click();
    await expect(page.locator(".stats-narrowed")).toHaveCount(0);
    await expect(tile(page, "Runs")).toHaveText(String(runs(shown)));
});

test("compares the average run of each kind on each peon, and of any two things", async ({ page }) => {
    await openStats(page);
    const matrix = page.locator(".stats-matrix");
    const column = async (name: string) => (await matrix.locator("thead th").allTextContents()).indexOf(name);
    const cell = async (row: string, peon: string) => matrix.locator("tbody tr").filter({ has: page.locator("th", { hasText: row }) }).locator("th, td").nth(await column(peon));
    // A row for each kind and a column for each peon, the busiest first.
    await expect(matrix.locator("thead th")).toHaveText(["Kind", "big-peon", "my-peon", "twin-peon"]);
    await expect(matrix.locator("tbody th")).toHaveText(["image.generate", "mesh.generate", "image.edit", "test.echo"]);
    await expect(await cell("image.generate", "big-peon")).toContainText("20 s");
    await expect(await cell("image.generate", "twin-peon")).toContainText("30 s");
    await expect(await cell("image.generate", "my-peon")).toContainText("45 s");
    // my-peon edited no picture.
    await expect(await cell("image.edit", "my-peon")).toHaveText("–");

    await page.getByLabel("Columns").selectOption({ label: "Quest giver" });
    await expect(matrix.locator("thead th")).toHaveText(["Kind", "my-project", "my-editor"]);
    await expect(matrix).toHaveScreenshot("stats-compared.png");
});
