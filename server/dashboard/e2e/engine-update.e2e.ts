// An engine with updates of its own (CONTEXT.md, decision 89): the peon's page says that a newer release is out, on its machine and on the
// dashboard alike, and one click moves the plugin to it.

import { expect, type Page, test } from "@playwright/test";
import { FakePeon, peonNow, type Progress, startPeon, updatedEngine } from "./fake-peon";
import { openPeonToControl } from "./fake-server";

const progress: Progress = { questModel: 0, otherModel: 0 };

const card = (on: Pick<Page, "locator">) => on.locator("#setup .setup-plugin").filter({ hasText: "my-plugin" });

test("a newer release of an engine is offered with its size, and one click moves the plugin to it", async ({ page }) => {
    const served = await startPeon(progress, new FakePeon(progress).withUpdate());
    try {
        await page.clock.setFixedTime(new Date(peonNow));
        await page.goto(served.url);
        // The tab says from afar that there is something in it.
        await expect(page.locator("#setup-dot")).toBeVisible();
        await page.getByRole("tab", { name: /^Setup/ }).click();
        await expect(card(page)).toContainText(`${updatedEngine.name} ${updatedEngine.newer.release} is out`);
        await expect(card(page)).toHaveScreenshot("engine-update.png");

        await card(page).getByRole("button", { name: "Update: 512 MB" }).click();

        await expect(card(page).getByRole("button", { name: /^Update/ })).toHaveCount(0);
        await expect(card(page)).toContainText(`${updatedEngine.name} ${updatedEngine.newer.release}`);
        await expect(card(page).getByRole("button", { name: "Turn my-plugin off" })).toBeVisible();
        await expect(page.locator("#setup-dot")).toBeHidden();
        expect(served.peon.changes.map(({ path, body }) => ({ path, body }))).toEqual([{ path: "engines/my-plugin/update", body: { release: updatedEngine.newer.release } }]);
    } finally {
        await served.close();
    }
});

test("on the dashboard, the same page offers the update", async ({ page }) => {
    const fake = new FakePeon(progress).withUpdate();
    await openPeonToControl(page, peonNow, (request) => fake.answer(request));
    await page.getByRole("link", { name: "Control" }).click();
    const frame = page.frameLocator(".peon-frame");
    await frame.getByRole("tab", { name: /^Setup/ }).click();

    await card(frame).getByRole("button", { name: /^Update/ }).click();

    await expect(card(frame).getByRole("button", { name: /^Update/ })).toHaveCount(0);
    expect(fake.changes.map((change) => change.path)).toEqual(["engines/my-plugin/update"]);
});
