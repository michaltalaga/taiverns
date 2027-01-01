// A tAIvern's history: each quest names the peon that ran it in its row's top right corner, beside an icon of its kind,
// and the list shows the quests of one peon, kind, model or tag at a time, each chosen from a list, alone or together.

import type { JobSummary } from "@taiverns/shared";
import { expect, type Page, test } from "@playwright/test";
import { duration } from "../src/format";
import { history, machines, now, openHistory, questGiver } from "./fake-server";

/** A window this tall shows the whole list, on a phone too: scrolled to, the page's header would be over it. */
const wholeList = 2000;

const rows = (page: Page) => page.locator(".job-row");
const list = (page: Page, label: string) => page.getByLabel(label, { exact: true });

/** The ids of the history's quests that `test` picks, in its order. */
const which = (test: (quest: JobSummary) => boolean) => history.filter(test).map((quest) => quest.id);
const peonId = (name: string) => machines.find((machine) => machine.key.name === name)!.key.id;

const shownIds = async (page: Page) => (await rows(page).evaluateAll((links) => links.map((link) => (link as HTMLAnchorElement).hash))).map((hash) => hash.split("/").pop());

test("shows each quest's kind by an icon two lines tall at its row's left, and its peon in the top right corner, level with its title", async ({ page }) => {
    await openHistory(page);
    await expect(rows(page)).toHaveCount(history.length);
    for (const row of await rows(page).all()) {
        const box = (part: string) => row.locator(part).boundingBox();
        const [rowBox, iconBox, titleBox, peonBox] = await Promise.all([row.boundingBox(), box(".kind-icon"), box(".row-title"), box(".pill-peon")]);
        // The icon is at the row's left, from the top of its title, as tall as two lines of it; the peon is as close to
        // the row's right edge as the icon is to its left, and as high as the title, however tall the row is, with a
        // quest's progress or its error under the title.
        const margin = iconBox!.x - rowBox!.x;
        expect(iconBox!.y).toBeCloseTo(titleBox!.y, 0);
        expect(iconBox!.height).toBeGreaterThan(1.8 * titleBox!.height);
        expect(rowBox!.x + rowBox!.width - (peonBox!.x + peonBox!.width)).toBeCloseTo(margin, 0);
        expect(peonBox!.y + peonBox!.height / 2).toBeCloseTo(titleBox!.y + titleBox!.height / 2, 0);
        // Who posted it is on its title line, after its kind, and its tags are under it.
        await expect(row.locator(".row-title .pill-giver")).toHaveText(questGiver.name);
        await expect(row.locator(".row-title .tag")).toHaveCount(0);
    }
    // Quests of different kinds have different icons, and quests of one kind the same.
    const icons = await rows(page).locator(".kind-icon svg").evaluateAll((svgs) => svgs.map((svg) => svg.innerHTML));
    const kinds = history.map((quest) => quest.kind);
    for (const [i, kind] of kinds.entries()) for (const [j, other] of kinds.entries()) expect(icons[i] === icons[j]).toBe(kind === other);
    await page.setViewportSize({ width: 1280, height: wholeList });
    await expect(page.locator(".list")).toHaveScreenshot("history.png");
});

test("shows the quests of the peon chosen, and all of them again for any peon", async ({ page }) => {
    await openHistory(page);
    await expect(rows(page)).toHaveCount(history.length);

    await list(page, "Peon").selectOption({ label: "big-peon" });
    await expect.poll(() => shownIds(page)).toEqual(which((quest) => quest.lastWorker === peonId("big-peon")));
    await expect(rows(page).locator(".pill-peon .pill-name")).toHaveText(which((quest) => quest.lastWorker === peonId("big-peon")).map(() => "big-peon"));

    await list(page, "Peon").selectOption({ label: "my-peon" });
    await expect.poll(() => shownIds(page)).toEqual(which((quest) => quest.lastWorker === peonId("my-peon")));

    await list(page, "Peon").selectOption({ label: "Any peon" });
    await expect(rows(page)).toHaveCount(history.length);
});

test("offers the kinds, models and tags the quests have, each once, and shows the quests of the one chosen", async ({ page }) => {
    await openHistory(page);
    const offered = async (label: string) => (await list(page, label).locator("option").allTextContents()).slice(1);
    const each = (values: (string | null)[]) => [...new Set(values.filter((value) => value !== null))].sort();
    await expect.poll(() => offered("Kind")).toEqual(each(history.map((quest) => quest.kind)));
    expect(await offered("Model")).toEqual(each(history.map((quest) => quest.model)));
    expect(await offered("Tag")).toEqual(each(history.flatMap((quest) => quest.tags)));

    await list(page, "Kind").selectOption("mesh.reconstruct");
    await expect.poll(() => shownIds(page)).toEqual(which((quest) => quest.kind === "mesh.reconstruct"));
    await list(page, "Kind").selectOption({ label: "Any kind" });

    await list(page, "Model").selectOption("my-image-model");
    await expect.poll(() => shownIds(page)).toEqual(which((quest) => quest.model === "my-image-model"));
    await list(page, "Model").selectOption({ label: "Any model" });

    await list(page, "Tag").selectOption("landing-page");
    await expect.poll(() => shownIds(page)).toEqual(which((quest) => quest.tags.includes("landing-page")));
    await expect(rows(page).locator(".tag-match")).toHaveCount(which((quest) => quest.tags.includes("landing-page")).length);
});

test("narrows the list by state, peon, kind, model and tag together, and says when none is left", async ({ page }) => {
    await openHistory(page);
    await list(page, "Peon").selectOption({ label: "my-peon" });
    await list(page, "Tag").selectOption("landing-page");
    await list(page, "Model").selectOption("my-image-model");
    await list(page, "Kind").selectOption("image.generate");
    await expect.poll(() => shownIds(page)).toEqual(which((quest) => quest.lastWorker === peonId("my-peon") && quest.tags.includes("landing-page") && quest.model === "my-image-model" && quest.kind === "image.generate"));
    await expect(rows(page)).not.toHaveCount(0);

    await page.getByRole("button", { name: "Failed", exact: true }).click();
    await expect(rows(page)).toHaveCount(0);
    await expect(page.locator(".empty")).toBeVisible();
    await expect(page.locator(".list-filters")).toHaveScreenshot("history-filters.png");
});

test("shows when each quest was posted and when it ended, and how long its peon worked on it, its wait in line left out", async ({ page }) => {
    await openHistory(page);
    await expect(rows(page)).toHaveCount(history.length);
    for (const [index, quest] of history.entries()) {
        const row = rows(page).nth(index);
        const shownTimes = await row.locator(".row-times time").evaluateAll((times) => times.map((time) => time.getAttribute("datetime")));
        expect(shownTimes).toEqual(quest.endedAt === null ? [quest.createdAt] : [quest.createdAt, quest.endedAt]);
        const processed = Date.parse(quest.endedAt ?? new Date(now).toISOString()) - Date.parse(quest.startedAt!);
        await expect(row.locator(".processing")).toContainText(duration(processed));
        if (quest.endedAt !== null) await expect(row.locator(".processing")).not.toContainText(duration(Date.parse(quest.endedAt) - Date.parse(quest.createdAt)));
    }
    // Times stay readable on a phone: each part of a row in its place, none over another.
    await page.setViewportSize({ width: 390, height: wholeList });
    await expect(page.locator(".list")).toHaveScreenshot("history-phone.png");
});
