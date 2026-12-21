// The dashboard's end-to-end tests: its production build, served by `vite preview`, clicked through in Chromium. Each test
// answers the server's API itself (e2e/fake-server.ts), so what a page shows is fixed, and no server runs.

import { defineConfig, devices } from "@playwright/test";

const port = 4317;
const origin = `http://127.0.0.1:${port}`;
/** The share of a screenshot's pixels that may differ from the one kept: a browser's own update moves a few. */
const screenshotTolerance = 0.01;

export default defineConfig({
    testDir: "e2e",
    testMatch: "*.e2e.ts",
    forbidOnly: !!process.env.CI,
    reporter: process.env.CI ? [["github"], ["list"]] : "list",
    // Times of day and dates read alike on every machine.
    use: { ...devices["Desktop Chrome"], baseURL: origin, trace: "off", locale: "en-US", timezoneId: "UTC" },
    expect: { toHaveScreenshot: { maxDiffPixelRatio: screenshotTolerance } },
    webServer: { command: `npm run build && npx vite preview --host 127.0.0.1 --port ${port} --strictPort`, url: origin, reuseExistingServer: !process.env.CI },
});
