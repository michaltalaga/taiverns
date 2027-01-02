// A tAIvern's Models tab, as its owner updates a model there: what it is now, what it would be, and the better files found
// for it on Hugging Face (DESIGN.md, "Updating a model").

import { expect, type Locator, type Page, test } from "@playwright/test";
import { openModels, speechModel } from "./fake-models";
import { peon } from "./fake-server";

// Tall enough that the form is in view whole, for its screenshot.
test.use({ viewport: { width: 1280, height: 1900 } });

const card = (page: Page, name: string) => page.locator(".model-card").filter({ has: page.getByRole("heading", { name: new RegExp(`^${name}\\b`) }) });
const form = (page: Page) => page.locator(".version-form");
/** The form's row of the file that plays a role, by what its plugin says of it. */
const row = (page: Page, about: string) => form(page).locator(".file-row").filter({ hasText: about });
const speechFile = (page: Page) => row(page, "The model's own weights");
const submit = (page: Page) => form(page).getByRole("button", { name: "Update", exact: true });
const choice = (from: Locator, path: string) => from.locator(".hub-files li").filter({ hasText: path });

async function openUpdate(page: Page) {
    await card(page, speechModel.name).getByRole("button", { name: "Update", exact: true }).click();
    await expect(form(page)).toBeVisible();
}

test("says what each model is by where its files came from, and which has a better file out", async ({ page }) => {
    await openModels(page);
    await expect(card(page, "my-speech-model").locator(".better-files")).toContainText("my-speech-model-BF16.gguf");
    // The biggest of the image model's files is too big for the peon's GPU, and the own model's file isn't from Hugging Face.
    await expect(card(page, "my-image-model")).toContainText("the biggest that should fit a 16 GB GPU");
    await expect(page.locator(".better-files")).toHaveCount(1);
    await expect(page.locator("main")).toHaveScreenshot("models.png");
});

test("updates a model to its bigger file, showing what it has now and what it will have, then what each peon has to fetch; and goes back", async ({ page }) => {
    const { asked } = await openModels(page);
    await openUpdate(page);
    // The better file is filled in already, beside the one it takes the place of.
    await expect(speechFile(page).locator(".file-row-now")).toContainText("my-speech-model-Q8_0.gguf");
    await expect(speechFile(page).locator(".file-row-after")).toContainText("my-speech-model-BF16.gguf");
    await expect(row(page, "The projector").locator(".file-row-now")).toHaveCount(0);
    await expect(form(page)).toHaveScreenshot("update-model.png");
    expect(asked).toEqual([]);

    await submit(page).click();
    await expect(form(page)).toHaveCount(0);
    const { name, request } = asked[0]!;
    expect(name).toBe(speechModel.name);
    expect(request.files.map((file) => file.path)).toEqual(["my-speech-model-BF16.gguf", "projector-BF16.gguf"]);
    expect(request.files[1]).toEqual(speechModel.files[1]);

    const done = page.getByRole("status").filter({ hasText: speechModel.name });
    await expect(done.getByRole("link", { name: peon.name })).toHaveAttribute("href", new RegExp(`/workers/${peon.id}$`));
    await expect(done).toHaveScreenshot("updated-model.png");
    await expect(card(page, speechModel.name).locator(".better-files")).toHaveCount(0);

    await card(page, speechModel.name).getByRole("button", { name: "1 older version" }).click();
    await card(page, speechModel.name).getByRole("button", { name: "Use this version" }).click();
    await expect(card(page, speechModel.name).locator(".better-files")).toBeVisible();
});

test("keeps the file it has, or takes another: one of its repository, or a newer model's from a repository of its own", async ({ page }) => {
    const { asked } = await openModels(page);
    await openUpdate(page);
    await speechFile(page).getByRole("button", { name: "Keep as it is now" }).click();
    await expect(speechFile(page).locator(".file-row-now")).toHaveCount(0);
    await expect(submit(page)).toBeDisabled();

    await speechFile(page).locator("summary").click();
    await choice(speechFile(page), "my-speech-model-Q4_K_M.gguf").getByRole("button", { name: "Use this" }).click();
    await expect(speechFile(page).locator(".file-row-after")).toContainText("my-speech-model-Q4_K_M.gguf");
    await expect(submit(page)).toBeEnabled();

    await form(page).getByRole("button", { name: "From Hugging Face" }).click();
    await form(page).getByLabel("Its address on Hugging Face").fill("my-org/my-speech-model-2-GGUF");
    await form(page).getByRole("button", { name: "Read it" }).click();
    await expect(choice(speechFile(page), "my-speech-model-2-BF16.gguf")).toContainText("too big");
    await expect(form(page)).toHaveScreenshot("newer-model.png");
    await choice(speechFile(page), "my-speech-model-2-Q8_0.gguf").getByRole("button", { name: "Use this" }).click();
    await expect(speechFile(page).locator(".file-row-after")).toContainText("my-speech-model-2-Q8_0.gguf");
    await submit(page).click();
    await expect(form(page)).toHaveCount(0);
    expect(asked[0]!.request.files.map((file) => file.path)).toEqual(["my-speech-model-2-Q8_0.gguf", "projector-BF16.gguf"]);
});

test("leaves a model as it is when asked to, and says when Hugging Face can't be asked, leaving the files to be chosen by hand", async ({ page }) => {
    const { asked } = await openModels(page, true);
    await expect(page.locator(".better-files")).toHaveCount(0);
    await openUpdate(page);
    await expect(form(page).locator(".callout-warning")).toContainText("my-org/my-speech-model-GGUF");
    await expect(submit(page)).toBeDisabled();
    await form(page).getByRole("button", { name: "Cancel" }).click();
    await expect(form(page)).toHaveCount(0);
    expect(asked).toEqual([]);
});
