// A tAIvern's peons, on its Peons tab: the most powerful first, and in the same order however their work changes, so that
// a card stays where it was from one refresh of the board to the next; and a peon that won't come back, deleted there by
// its user (CONTEXT.md, decision 83).

import { expect, type Page, test } from "@playwright/test";
import { machines, openPeons, peon } from "./fake-server";

// Tall enough that the whole grid of cards is in view, under the page's header, for its screenshot.
test.use({ viewport: { width: 1280, height: 1600 } });

const cards = (page: Page) => page.locator(".worker-grid .worker");
const names = (page: Page) => cards(page).locator("h3").allTextContents();
const offlineCard = (page: Page) => page.locator(".worker-offline");
const deleteButtons = (page: Page) => cards(page).getByRole("button", { name: "Delete", exact: true });
const deleteForm = (page: Page) => page.getByRole("form", { name: /^Delete/ });
const whereRunsGo = (page: Page) => deleteForm(page).getByLabel("The quests it ran");
/** The peons that have joined the tAIvern, listed under the cards, connected or not. */
const rows = (page: Page) => page.locator(".row").filter({ has: page.getByRole("button", { name: "Remove" }) });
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

test("deletes an offline peon of the user's, whose quests stay under its name: its card and its row go, and the tAIvern's history still knows it", async ({ page }) => {
    const peons = await openPeons(page);
    await expect(cards(page)).toHaveCount(machines.length + 1);
    // Only the offline peon can be deleted, and the list under the cards says too that it isn't connected.
    await expect(deleteButtons(page)).toHaveCount(1);
    const gone = peons.offlineKey().name;
    await expect(offlineCard(page).locator("h3")).toHaveText(gone);
    await expect(rows(page).filter({ hasText: "Not connected" })).toHaveCount(1);
    await expect(rows(page).filter({ hasText: "Not connected" })).toContainText(gone);

    await deleteButtons(page).click();
    await deleteForm(page).getByRole("button", { name: "Cancel" }).click();
    await expect(deleteForm(page)).toHaveCount(0);
    expect(peons.runsTo).toEqual([]);

    await deleteButtons(page).click();
    // No other peon is named after its machine, so its quests stay its own unless the user picks one.
    await expect(whereRunsGo(page)).toHaveValue("");
    await deleteForm(page).getByRole("button", { name: "Delete the peon" }).click();
    await expect(offlineCard(page)).toHaveCount(0);
    expect(peons.runsTo).toEqual([null]);
    await expect(cards(page)).toHaveCount(machines.length);
    await expect(rows(page)).toHaveCount(machines.length);
    await expect(rows(page).filter({ hasText: gone })).toHaveCount(0);

    await page.getByRole("link", { name: "History" }).first().click();
    await expect(page.getByLabel("Peon", { exact: true }).locator("option", { hasText: gone })).toHaveCount(1);
});

test("offers to move a deleted peon's quests to its user's other peons, having picked the one with its name, as of a machine paired twice", async ({ page }) => {
    const namesake = machines[0]!.key;
    const peons = await openPeons(page, { name: namesake.name });
    await deleteButtons(page).click();
    await expect(whereRunsGo(page)).toHaveValue(namesake.id);
    await expect(whereRunsGo(page).locator("option:checked")).toHaveText(`Move to the other ${namesake.name}`);
    await expect(whereRunsGo(page).locator("option")).toHaveCount(1 + machines.length);
    await expect(offlineCard(page)).toHaveScreenshot("delete-peon.png");

    await whereRunsGo(page).selectOption({ label: `Move to ${peon.name}` });
    await deleteForm(page).getByRole("button", { name: "Delete the peon" }).click();
    await expect(offlineCard(page)).toHaveCount(0);
    expect(peons.runsTo).toEqual([peon.id]);
});

test("leaves another member's offline peon to its user to delete, and takes its card away once the owner removes it from the tAIvern", async ({ page }) => {
    const peons = await openPeons(page, { accountId: "account-2" });
    await expect(offlineCard(page)).toBeVisible();
    await expect(deleteButtons(page)).toHaveCount(0);

    page.once("dialog", (dialog) => void dialog.accept());
    await rows(page).filter({ hasText: peons.offlineKey().name }).getByRole("button", { name: "Remove" }).click();
    await expect(offlineCard(page)).toHaveCount(0);
    expect(peons.offlineKey()).toMatchObject({ pools: [], revokedAt: null });
    await expect(cards(page)).toHaveCount(machines.length);
});
