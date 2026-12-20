// A tAIvern's history: each quest names the peon that ran it in its row's top right corner, and the list shows the quests
// of one peon at a time, alone or with the filters by state and tag.

import { expect, type Page, test } from "@playwright/test";
import { history, machines, openHistory } from "./fake-server";

const rows = (page: Page) => page.locator(".job-row");
const peonFilter = (page: Page) => page.getByLabel("Peon", { exact: true });

/** The quests of the history that the peon of `name` ran. */
function ranBy(name: string): string[] {
    const id = machines.find((machine) => machine.key.name === name)!.key.id;
    return history.filter((quest) => quest.lastWorker === id).map((quest) => quest.id);
}

const shownIds = async (page: Page) => (await rows(page).evaluateAll((links) => links.map((link) => (link as HTMLAnchorElement).hash))).map((hash) => hash.split("/").pop());

test("names the peon of each quest in the top right corner of its row", async ({ page }) => {
    await openHistory(page);
    await expect(rows(page)).toHaveCount(history.length);
    for (const row of await rows(page).all()) {
        const [rowBox, peonBox] = [await row.boundingBox(), await row.locator(".row-peon").boundingBox()];
        // The peon is at the row's right edge, in its upper half, where nothing else of the row is.
        expect(rowBox!.x + rowBox!.width - (peonBox!.x + peonBox!.width)).toBeLessThan(24);
        expect(peonBox!.y - rowBox!.y).toBeLessThan(rowBox!.height / 2);
    }
    await expect(page.locator(".list")).toHaveScreenshot("history.png");
});

test("shows the quests of the peon chosen, and all of them again for any peon", async ({ page }) => {
    await openHistory(page);
    await expect(rows(page)).toHaveCount(history.length);

    await peonFilter(page).selectOption({ label: "big-peon" });
    await expect.poll(() => shownIds(page)).toEqual(ranBy("big-peon"));
    await expect(rows(page).locator(".row-peon-name")).toHaveText(ranBy("big-peon").map(() => "big-peon"));

    await peonFilter(page).selectOption({ label: "my-peon" });
    await expect.poll(() => shownIds(page)).toEqual(ranBy("my-peon"));

    await peonFilter(page).selectOption({ label: "Any peon" });
    await expect(rows(page)).toHaveCount(history.length);
});

test("filters by peon together with state and tag, and says when none is left", async ({ page }) => {
    await openHistory(page);
    await peonFilter(page).selectOption({ label: "my-peon" });
    await page.getByLabel("Tag", { exact: true }).fill("my-project");
    await page.getByRole("button", { name: "Show", exact: true }).click();
    const tagged = history.filter((quest) => ranBy("my-peon").includes(quest.id) && quest.tags.includes("my-project")).map((quest) => quest.id);
    await expect.poll(() => shownIds(page)).toEqual(tagged);

    await page.getByRole("button", { name: "Failed", exact: true }).click();
    await expect(rows(page)).toHaveCount(0);
    await expect(page.locator(".empty")).toBeVisible();
    await expect(page.locator(".filters")).toHaveScreenshot("history-filters.png");
});
