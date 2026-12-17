// A picture on a quest's page: a click opens it large over the page, to zoom into and move around, and a click beside it
// closes it; a Ctrl-click opens it in a new tab instead.

import { expect, type Locator, type Page, test } from "@playwright/test";
import { lightboxTools } from "../src/words";
import { openQuest } from "./fake-server";

test.beforeEach(async ({ page }) => {
    await openQuest(page);
});

const thumbnail = (page: Page) => page.getByRole("figure").getByRole("img");

async function openLightbox(page: Page): Promise<{ lightbox: Locator; picture: Locator }> {
    await thumbnail(page).click();
    const lightbox = page.getByRole("dialog");
    const picture = lightbox.getByRole("img");
    await expect(lightbox).toBeVisible();
    await expect(picture).toBeVisible();
    return { lightbox, picture };
}

interface Box {
    x: number;
    y: number;
    width: number;
    height: number;
}

async function box(locator: Locator): Promise<Box> {
    const found = await locator.boundingBox();
    if (found === null) throw new Error("Not shown.");
    return found;
}

/** Whether two boxes are the same but for layout's rounding, a fraction of a pixel. */
function expectSameBox(actual: Box, expected: Box): void {
    for (const side of ["x", "y", "width", "height"] as const) expect(actual[side]).toBeCloseTo(expected[side], 0);
}

test("a click on a picture opens it over the page, whole, and a click beside it closes it", async ({ page, context }) => {
    const { lightbox, picture } = await openLightbox(page);
    expect(context.pages()).toHaveLength(1);
    const viewport = page.viewportSize()!;
    const fitted = await box(picture);
    expect(fitted.width).toBeLessThanOrEqual(viewport.width);
    expect(fitted.height).toBeLessThanOrEqual(viewport.height);
    await expect(page).toHaveScreenshot("lightbox.png", { mask: [lightbox.getByTitle(lightboxTools.fit)] });

    await picture.click();
    await expect(lightbox).toBeVisible();
    await page.mouse.click(fitted.x / 2, fitted.y + fitted.height / 2);
    await expect(lightbox).toBeHidden();
});

test("zooms with its buttons, the wheel and a double-click, and a drag moves the zoomed picture", async ({ page }) => {
    const { lightbox, picture } = await openLightbox(page);
    const fitted = await box(picture);
    const zoomIn = lightbox.getByRole("button", { name: lightboxTools.zoomIn });
    const zoomOut = lightbox.getByRole("button", { name: lightboxTools.zoomOut });
    await expect(zoomOut).toBeDisabled();

    await zoomIn.click();
    expect((await box(picture)).width).toBeGreaterThan(fitted.width);
    await zoomOut.click();
    expectSameBox(await box(picture), fitted);

    const centre = { x: fitted.x + fitted.width / 2, y: fitted.y + fitted.height / 2 };
    await page.mouse.move(centre.x, centre.y);
    await page.mouse.wheel(0, -300);
    await expect.poll(async () => (await box(picture)).width).toBeGreaterThan(fitted.width);

    // A drag moves it with the pointer, and letting go beside it closes nothing.
    const before = await box(picture);
    await page.mouse.down();
    await page.mouse.move(centre.x + 200, centre.y + 120, { steps: 8 });
    await page.mouse.up();
    const after = await box(picture);
    expect(after.x).toBeGreaterThan(before.x);
    expect(after.y).toBeGreaterThan(before.y);
    expect(after.width).toBeCloseTo(before.width, 0);
    await expect(lightbox).toBeVisible();

    await lightbox.getByTitle(lightboxTools.fit).click();
    expectSameBox(await box(picture), fitted);

    await picture.dblclick();
    expect((await box(picture)).width).toBeGreaterThan(fitted.width);
    await picture.dblclick();
    expectSameBox(await box(picture), fitted);
    await expect(lightbox).toBeVisible();
});

test("closes with Escape and with its close button", async ({ page }) => {
    const first = await openLightbox(page);
    await page.keyboard.press("Escape");
    await expect(first.lightbox).toBeHidden();

    const second = await openLightbox(page);
    await second.lightbox.getByRole("button", { name: lightboxTools.close }).click();
    await expect(second.lightbox).toBeHidden();
});

test("a Ctrl-click opens the picture in a new tab instead, and so does the lightbox's own button", async ({ page, context }) => {
    const ctrlClicked = context.waitForEvent("page");
    await thumbnail(page).click({ modifiers: ["ControlOrMeta"] });
    expect((await ctrlClicked).url()).toMatch(/^blob:/);
    await expect(page.getByRole("dialog")).toBeHidden();

    const { lightbox } = await openLightbox(page);
    const opened = context.waitForEvent("page");
    await lightbox.getByRole("link", { name: lightboxTools.newTab }).click();
    expect((await opened).url()).toMatch(/^blob:/);
});

test.describe("on a touch screen", () => {
    test.use({ hasTouch: true });

    test("two fingers spreading zoom the picture in, and lifting them leaves it open", async ({ page }) => {
        const { lightbox, picture } = await openLightbox(page);
        const fitted = await box(picture);
        const centre = { x: fitted.x + fitted.width / 2, y: fitted.y + fitted.height / 2 };
        const cdp = await page.context().newCDPSession(page);
        const fingers = (type: "touchStart" | "touchMove" | "touchEnd", apart: number) =>
            cdp.send("Input.dispatchTouchEvent", {
                type,
                touchPoints: type === "touchEnd" ? [] : [{ id: 0, x: centre.x - apart / 2, y: centre.y }, { id: 1, x: centre.x + apart / 2, y: centre.y }],
            });

        await fingers("touchStart", 100);
        for (const apart of [150, 200, 250, 300]) await fingers("touchMove", apart);
        await fingers("touchEnd", 0);
        await expect.poll(async () => (await box(picture)).width).toBeGreaterThan(fitted.width * 2);
        await expect(lightbox).toBeVisible();
    });
});
