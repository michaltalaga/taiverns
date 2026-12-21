// A tAIvern's board: a quest that has ended names the peon that ran it, and opens the quest's page, which names it at its
// top too, and tells how long its peon worked on it from how long it took since it was posted.

import { expect, test } from "@playwright/test";
import { duration } from "../src/format";
import { job as quest, openBoard, openQuest, peon } from "./fake-server";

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

test("a quest's page shows how long its peon worked on it, by phase, apart from when it was posted and ended", async ({ page }) => {
    await openQuest(page);
    const fact = (label: string) => page.locator(".fact").filter({ has: page.locator("dt", { hasText: label }) }).locator("dd");
    const record = quest.attempts.at(-1)!.record!;
    await expect(fact("Processing")).toContainText(duration(Date.parse(quest.endedAt!) - Date.parse(quest.startedAt!)));
    await expect(fact("Processing").locator(".tag")).toHaveText(Object.entries(record.timings).map(([phase, milliseconds]) => `${phase} ${duration(milliseconds)}`));
    await expect(fact("Ended")).toContainText(duration(Date.parse(quest.endedAt!) - Date.parse(quest.createdAt)));
    await expect(page.locator(".facts").first()).toHaveScreenshot("quest-times.png");
});
