// A peon's own page, which its watchdog serves on the machine (e2e/fake-peon.ts): it is drawn again every second and at each of
// the peon's changes, in place, so that text selected on it, to copy, stays selected while what is around it moves on.

import { expect, type Locator, type Page, test } from "@playwright/test";
import { otherModel, peonNow, type Progress, questModel, type ServedPeon, startPeon } from "./fake-peon";

const gigabyte = 1024 ** 3;
const first: Progress = { questModel: gigabyte, otherModel: gigabyte / 2 };
const later: Progress = { questModel: 2 * gigabyte, otherModel: gigabyte };

let peon: ServedPeon;

test.beforeEach(async ({ page }) => {
    peon = await startPeon(first);
    // The peon's clock and the page's agree, so that how long things have taken stays the same.
    await page.clock.setFixedTime(new Date(peonNow));
    await page.goto(peon.url);
});

test.afterEach(async () => {
    await peon.close();
});

/** Selects an element's text as a person does, dragging the pointer across it, and gives what was selected. */
async function selectByDragging(page: Page, text: Locator): Promise<string> {
    const box = await text.boundingBox();
    if (box === null) throw new Error("Not shown.");
    const middle = box.y + box.height / 2;
    await page.mouse.move(box.x + 1, middle);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width - 1, middle, { steps: 5 });
    await page.mouse.up();
    return selection(page);
}

const selection = (page: Page) => page.evaluate(() => window.getSelection()?.toString() ?? "");

const tab = (page: Page, name: string) => page.getByRole("tab", { name: new RegExp(`^${name}`) });

test("on the Now tab, the quest's model selected stays selected while its download goes on", async ({ page }) => {
    const board = page.locator("#board");
    const download = board.locator(".meter").first();
    await expect(download).toContainText("1.00 GB of 4.00 GB");
    await expect(board).toHaveScreenshot("peon-now.png");

    const model = board.locator(".facts b").getByText(`${questModel.name}@${questModel.version}`, { exact: true });
    const selected = await selectByDragging(page, model);
    expect(selected).toBe(`${questModel.name}@${questModel.version}`);

    peon.report(later);
    await expect(download).toContainText("2.00 GB of 4.00 GB");
    expect(await selection(page)).toBe(selected);
});

test("on the Quests tab, the quest in hand's model selected stays selected while its download goes on", async ({ page }) => {
    await tab(page, "Quests").click();
    const hand = page.locator("#quests-hand");
    const download = hand.locator(".meter").first();
    await expect(download).toContainText("1.00 GB of 4.00 GB");
    await expect(page.locator("#quests")).toHaveScreenshot("peon-quests.png");

    const selected = await selectByDragging(page, hand.locator(".facts b").getByText(`${questModel.name}@${questModel.version}`, { exact: true }));
    expect(selected).toBe(`${questModel.name}@${questModel.version}`);

    peon.report(later);
    await expect(download).toContainText("2.00 GB of 4.00 GB");
    expect(await selection(page)).toBe(selected);
});

test("on the Setup tab, a model's name selected stays selected while another model is fetched", async ({ page }) => {
    await tab(page, "Setup").click();
    const setup = page.locator("#setup");
    const fetching = setup.locator(".meter").filter({ hasText: `Fetching ${otherModel.name}@${otherModel.version}` });
    await expect(fetching).toContainText("512 MB of 2.00 GB");
    await expect(setup).toHaveScreenshot("peon-setup.png");

    const selected = await selectByDragging(page, setup.locator("td .label").getByText(`${questModel.name}@${questModel.version}`, { exact: true }));
    expect(selected).toBe(`${questModel.name}@${questModel.version}`);

    peon.report(later);
    await expect(fetching).toContainText("1.00 GB of 2.00 GB");
    expect(await selection(page)).toBe(selected);
});

test("on the Setup tab, a plugin turned meanwhile elsewhere, as on the dashboard, isn't changed from what the page showed", async ({ page }) => {
    await tab(page, "Setup").click();
    const plugins = page.locator("#setup .setup-plugin");
    const turnOff = plugins.getByRole("button", { name: "Turn my-plugin off" });
    await expect(turnOff).toBeVisible();

    peon.peon.turn(false);
    await turnOff.click();
    await expect(plugins.getByRole("alert")).toBeVisible();
    // It shows the plugin as it is now, and changes it from there.
    await plugins.getByRole("button", { name: "Turn on my-plugin" }).click();
    await expect(turnOff).toBeVisible();
    expect(peon.peon.changes.map((change) => change.body)).toEqual([{ on: false, revision: "1" }, { on: true, build: null, revision: "2" }]);
});
