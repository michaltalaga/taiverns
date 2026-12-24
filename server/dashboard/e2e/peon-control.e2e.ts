// The user's own peon, controlled from the dashboard as on its machine (CONTEXT.md, decision 84): the peon's own page, in a
// frame, whose every question the dashboard passes on; and what shows in its place while the peon can't answer.

import { expect, type Locator, type Page, test } from "@playwright/test";
import { endedQuest, FakePeon, otherModel, peonNow, type Progress, questModel } from "./fake-peon";
import { openPeonToControl, peon, peonPageAddress } from "./fake-server";

// Tall enough for the peon's page, whose frame is as high as it is.
test.use({ viewport: { width: 1280, height: 1400 } });

const gigabyte = 1024 ** 3;
const first: Progress = { questModel: gigabyte, otherModel: gigabyte / 2 };
const later: Progress = { questModel: 2 * gigabyte, otherModel: gigabyte };

const control = (page: Page) => page.getByRole("link", { name: "Control" });
const frame = (page: Page) => page.frameLocator(".peon-frame");
const tab = (page: Page, name: string) => frame(page).getByRole("tab", { name: new RegExp(`^${name}`) });
const status = (page: Page) => page.locator(".page-title .status");

/**
 * Clicks `target` and answers the confirmation it opens, and that one alone: the click can end before its dialog is seen, so a listener
 * added after it, for the next dialog, would be handed this one too.
 */
async function clickAndAnswer(page: Page, target: Locator, yes: boolean) {
    await Promise.all([page.waitForEvent("dialog").then((dialog) => (yes ? dialog.accept() : dialog.dismiss())), target.click()]);
}

/** Opens the Peons tab with a fake peon behind the user's, and its page from its card. */
async function openPage(page: Page, fake: FakePeon) {
    const open = await openPeonToControl(page, peonNow, (request) => fake.answer(request));
    await control(page).click();
    await expect(page).toHaveURL(new RegExp(`${peonPageAddress.replace("/", "")}$`));
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(peon.name);
    return open;
}

test("shows what the peon does, as it goes on, from the peon's card", async ({ page }) => {
    const fake = new FakePeon(first);
    await openPage(page, fake);
    const download = frame(page).locator("#board .meter").first();
    await expect(download).toContainText("1.00 GB of 4.00 GB");
    await expect(frame(page).locator("#log .line")).toHaveCount(1);
    // The whole of the page is in view, with nothing to scroll inside the frame.
    await expect.poll(() => frame(page).locator("html").evaluate((html) => html.scrollHeight - html.clientHeight)).toBe(0);
    await expect(page.locator("main")).toHaveScreenshot("peon-control.png");

    fake.report(later);
    await expect(download).toContainText("2.00 GB of 4.00 GB");
    await expect(frame(page).locator("#log .line")).toHaveCount(1);
    expect(fake.changes).toEqual([]);
});

test("fits a phone's screen", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await openPage(page, new FakePeon(first));
    await expect(frame(page).locator("#board .meter").first()).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
    expect(await frame(page).locator("html").evaluate((html) => html.scrollWidth - html.clientWidth)).toBe(0);
    await expect(page).toHaveScreenshot("peon-control-phone.png");
});

test("changes the peon's setup while it is on a quest: a model fetched ahead, a plugin off, and not one changed meanwhile elsewhere", async ({ page }) => {
    const fake = new FakePeon(first);
    await openPage(page, fake);
    await tab(page, "Setup").click();
    const setup = frame(page).locator("#setup");
    await expect(setup.locator(".meter").filter({ hasText: `Fetching ${otherModel.name}` })).toContainText("512 MB of 2.00 GB");
    await expect(page.locator("main")).toHaveScreenshot("peon-control-setup.png");
    await setup.locator("tr").filter({ hasText: questModel.name }).getByRole("button", { name: /^Fetch it/ }).click();
    await expect(setup).toContainText("The peon fetches it.");

    // Its page is open on its machine too, where the plugin was turned off a moment ago.
    fake.turn(false);
    await setup.getByRole("button", { name: "Turn my-plugin off" }).click();
    await expect(setup.locator(".setup-plugin").getByRole("alert")).toBeVisible();
    await setup.locator(".setup-plugin").getByRole("button", { name: "Turn on my-plugin" }).click();
    await expect(setup.getByRole("button", { name: "Turn my-plugin off" })).toBeVisible();

    expect(fake.changes).toEqual([
        { method: "POST", path: `models/pool-1/${questModel.name}/fetch`, body: { version: questModel.version } },
        { method: "POST", path: "plugins/my-plugin", body: { on: false, revision: "1" } },
        { method: "POST", path: "plugins/my-plugin", body: { on: true, build: null, revision: "2" } },
    ]);
});

test("shows an ended quest's loot, and deletes the quest from the peon's page once the user says yes", async ({ page }) => {
    const fake = new FakePeon(first, true);
    await openPage(page, fake);
    await tab(page, "Quests").click();
    const ended = frame(page).locator("#quests-ended details");
    const loot = ended.getByRole("img");
    await expect.poll(() => loot.evaluate((image: HTMLImageElement) => [image.src.startsWith("blob:"), image.naturalWidth])).toEqual([true, 1600]);
    await expect(page.locator("main")).toHaveScreenshot("peon-control-quests.png");

    const remove = ended.getByRole("button", { name: "Delete from this page" });
    await clickAndAnswer(page, remove, false);
    await clickAndAnswer(page, remove, true);
    await expect(ended).toHaveCount(0);
    expect(fake.changes).toEqual([{ method: "DELETE", path: `jobs/${endedQuest.id}`, body: null }]);
});

test("shows an offline peon as offline and asks it nothing, and once it is back its page as it was left", async ({ page }) => {
    const open = await openPage(page, new FakePeon(first));
    await tab(page, "Setup").click();

    open.change({ activity: "offline" });
    await expect(page.getByText("This peon is offline.")).toBeVisible();
    await expect(status(page)).toHaveText("Offline");
    await expect(page.locator(".peon-frame")).toBeHidden();
    await expect(page.locator("main")).toHaveScreenshot("peon-control-offline.png");
    const asked = open.asked();
    await page.waitForTimeout(3_000);
    expect(open.asked()).toBe(asked);

    open.change({ activity: "idle" });
    await expect(frame(page).locator("#setup .setup-plugin")).toBeVisible();
    await expect(page.getByText("This peon is offline.")).toHaveCount(0);
    await expect(frame(page).locator("#lost")).toBeHidden();
});

test("says that a peon too old to be controlled from the dashboard needs an update, and asks it nothing", async ({ page }) => {
    const open = await openPeonToControl(page, peonNow, (request) => new FakePeon(first).answer(request), { servesPage: false });
    await expect(page.locator(".control-peon")).toContainText("Needs an update");
    await control(page).click();
    await expect(page.getByText("Update this peon to control it from here.")).toBeVisible();
    await expect(page.locator("main")).toHaveScreenshot("peon-control-update.png");
    expect(open.asked()).toBe(0);
});

test("offers no control of another member's peon, even at its page's address", async ({ page }) => {
    const open = await openPeonToControl(page, peonNow, (request) => new FakePeon(first).answer(request), { accountId: "account-2" });
    await expect(page.locator(".worker")).toHaveCount(1);
    await expect(control(page)).toHaveCount(0);

    await page.goto(peonPageAddress);
    await expect(page.getByText("There is no such page.")).toBeVisible();
    await expect(page.locator(".peon-frame")).toHaveCount(0);
    expect(open.asked()).toBe(0);
});
