// A plugin that is unsafe (CONTEXT.md, decision 88): its card says why, and it is turned on only on the peon's page on its own
// machine, by someone who said yes to that reason. On the dashboard, the same page says where to go instead.

import { expect, type Page, test } from "@playwright/test";
import { FakePeon, peonNow, type Progress, startPeon, unsafePlugin } from "./fake-peon";
import { openPeonToControl } from "./fake-server";

const progress: Progress = { questModel: 0, otherModel: 0 };
const withUnsafePlugin = () => new FakePeon(progress, false, true);

const card = (on: Pick<Page, "locator">) => on.locator("#setup .setup-plugin").filter({ hasText: unsafePlugin.name });

/** Clicks the button that turns the plugin on, answers the question it opens, and gives that question. */
async function turnOnAndAnswer(page: Page, yes: boolean): Promise<string> {
    const asked = page.waitForEvent("dialog").then(async (dialog) => {
        const question = dialog.message();
        await (yes ? dialog.accept() : dialog.dismiss());
        return question;
    });
    await Promise.all([asked, card(page).getByRole("button", { name: `Turn on ${unsafePlugin.name}` }).click()]);
    return asked;
}

test("on its machine, an unsafe plugin says why it is unsafe, and is turned on only once the person says yes to that", async ({ page }) => {
    const served = await startPeon(progress, withUnsafePlugin());
    try {
        await page.clock.setFixedTime(new Date(peonNow));
        await page.goto(served.url);
        await page.getByRole("tab", { name: /^Setup/ }).click();
        await expect(card(page)).toContainText(unsafePlugin.why);
        await expect(card(page)).toHaveScreenshot("unsafe-plugin.png");

        expect(await turnOnAndAnswer(page, false)).toContain(unsafePlugin.why);
        expect(served.peon.changes).toEqual([]);
        await turnOnAndAnswer(page, true);
        await expect(card(page).getByRole("button", { name: `Turn ${unsafePlugin.name} off` })).toBeVisible();
        // It still says why once it is on.
        await expect(card(page)).toContainText(unsafePlugin.why);
        expect(served.peon.changes.map((change) => change.body)).toEqual([{ on: true, build: null, revision: "1", warned: true }]);
    } finally {
        await served.close();
    }
});

test("on the dashboard, an unsafe plugin says why it is unsafe and that it is turned on at the peon's machine, with no button", async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 1400 });
    const fake = withUnsafePlugin();
    await openPeonToControl(page, peonNow, (request) => fake.answer(request));
    await page.getByRole("link", { name: "Control" }).click();
    const frame = page.frameLocator(".peon-frame");
    await frame.getByRole("tab", { name: /^Setup/ }).click();

    await expect(card(frame)).toContainText(unsafePlugin.why);
    await expect(card(frame).getByRole("button")).toHaveCount(0);
    await expect(card(frame)).toHaveScreenshot("unsafe-plugin-on-the-dashboard.png");
});
