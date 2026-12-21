// The page that approves a peon's pairing code: a new machine becomes a new peon, for the tAIverns picked; a machine paired
// again, as at the server's new address, takes its own peon's place, which keeps its tAIverns and history (CONTEXT.md,
// decision 80).

import { expect, type Page, test } from "@playwright/test";
import { openPairing, pairingCode, peon } from "./fake-server";

const peonChoice = (page: Page, name: string | RegExp) => page.getByRole("radio", { name });
const newPeon = (page: Page) => peonChoice(page, "A new peon");
const servedTaiverns = (page: Page) => page.getByRole("group", { name: "The tAIverns it serves" });

async function findThePeon(page: Page): Promise<void> {
    await page.getByLabel("The code the peon shows").fill(pairingCode);
    await page.getByRole("button", { name: "Find the peon" }).click();
}

test("puts a machine paired again in place of the peon named after it, which keeps its tAIverns", async ({ page }) => {
    const server = await openPairing(page, peon.name);
    await findThePeon(page);

    await expect(peonChoice(page, new RegExp(`^${peon.name}`))).toBeChecked();
    await expect(servedTaiverns(page)).toBeHidden();
    await expect(page.locator(".pairing")).toHaveScreenshot("paired-again.png");

    // Picking a new peon asks which tAIverns it serves; going back to the peon it was doesn't.
    await newPeon(page).check();
    await expect(servedTaiverns(page)).toBeVisible();
    await peonChoice(page, new RegExp(`^${peon.name}`)).check();
    await expect(servedTaiverns(page)).toBeHidden();

    await page.getByRole("button", { name: "Approve" }).click();
    await expect(page.getByRole("status")).toContainText(peon.name);
    expect(server.approvals).toEqual([{ code: pairingCode, replaces: peon.id }]);
    await expect(page.getByLabel("The code the peon shows")).toHaveValue("");
});

test("makes a machine none of the user's peons is named after a new peon, for the tAIverns picked", async ({ page }) => {
    const server = await openPairing(page, "a-new-machine");
    await findThePeon(page);

    await expect(newPeon(page)).toBeChecked();
    const taivern = servedTaiverns(page).getByRole("checkbox");
    await expect(taivern).toBeChecked();
    await taivern.uncheck();
    await expect(page.getByRole("button", { name: "Approve" })).toBeDisabled();
    await taivern.check();

    await page.getByRole("button", { name: "Approve" }).click();
    await expect(page.getByRole("status")).toContainText("a-new-machine");
    expect(server.approvals).toEqual([{ code: pairingCode, pools: [peon.pools![0]] }]);
});
