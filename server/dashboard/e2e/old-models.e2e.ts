// The files of models that none of the peon's tAIverns use any more (CONTEXT.md, decision 93): the peon's page says how much room they take,
// and removes them once the user says yes, on its machine and on the dashboard alike.

import { expect, type Locator, type Page, test } from "@playwright/test";
import { FakePeon, peonNow, type Progress, startPeon } from "./fake-peon";
import { openPeonToControl } from "./fake-server";

const progress: Progress = { questModel: 0, otherModel: 0 };

const card = (on: Pick<Page, "locator">) => on.locator("#setup section").filter({ has: on.locator("h2", { hasText: "Old model files" }) });
const remove = (on: Pick<Page, "locator">) => card(on).getByRole("button", { name: "Remove them: 3.00 GB" });

/** Clicks `target` and answers the confirmation it opens. */
async function clickAndAnswer(page: Page, target: Locator, yes: boolean) {
    await Promise.all([page.waitForEvent("dialog").then((dialog) => (yes ? dialog.accept() : dialog.dismiss())), target.click()]);
}

test("old model files are removed once the user says yes, and the card goes with them", async ({ page }) => {
    const served = await startPeon(progress, new FakePeon(progress).withOldModels());
    try {
        await page.clock.setFixedTime(new Date(peonNow));
        await page.goto(served.url);
        await page.getByRole("tab", { name: /^Setup/ }).click();
        await expect(card(page)).toHaveScreenshot("old-models.png");

        await clickAndAnswer(page, remove(page), false);
        await expect(remove(page)).toBeEnabled();
        expect(served.peon.changes).toEqual([]);

        await clickAndAnswer(page, remove(page), true);
        await expect(card(page)).toContainText("3 GB freed.");
        await expect(remove(page)).toHaveCount(0);
        expect(served.peon.changes.map((change) => change.path)).toEqual(["models/remove-old"]);

        await page.reload();
        await page.getByRole("tab", { name: /^Setup/ }).click();
        await expect(page.locator("#setup h2").first()).toBeVisible();
        await expect(card(page)).toHaveCount(0);
    } finally {
        await served.close();
    }
});

test("on the dashboard, nothing is removed while a tAIvern that may need the files doesn't answer", async ({ page }) => {
    const fake = new FakePeon(progress).withOldModels();
    await openPeonToControl(page, peonNow, (request) => fake.answer(request));
    await page.getByRole("link", { name: "Control" }).click();
    const frame = page.frameLocator(".peon-frame");
    await frame.getByRole("tab", { name: /^Setup/ }).click();
    await expect(remove(frame)).toBeVisible();

    fake.cutOffFromTavern();
    await clickAndAnswer(page, remove(frame), true);
    await expect(card(frame).getByRole("alert")).toBeVisible();
});
