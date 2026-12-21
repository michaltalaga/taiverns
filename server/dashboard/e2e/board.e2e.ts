// A tAIvern's board: a quest that has ended names the peon that ran it, and opens the quest's page, which names it at its top too.

import { expect, test } from "@playwright/test";
import { openBoard, peon } from "./fake-server";

test("a finished quest names the peon that ran it, and opens to its page", async ({ page }) => {
    await openBoard(page);
    const finished = page.locator(".job-row");
    await expect(finished).toHaveCount(1);
    await expect(finished).toContainText(peon.name);
    await expect(finished).toHaveScreenshot("finished-quest.png");

    await finished.click();
    await expect(page.locator(".page-header .pill-peon")).toHaveText(peon.name);
    await expect(page.locator(".attempt")).toContainText(peon.name);
});
