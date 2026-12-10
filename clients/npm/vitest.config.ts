import { defineConfig } from "vitest/config";

export default defineConfig({
    test: {
        projects: [
            // The logic: hashing, upload plans, downloads, events, the hub's metadata. No server.
            { test: { name: "unit", include: ["test/*.test.ts"] } },
            // The client against the real server under `wrangler dev`, which the global setup starts (or TAIVERNS_TEST_SERVER names).
            { test: { name: "contract", include: ["test/contract/*.test.ts"], globalSetup: ["test/contract/server.ts"], testTimeout: 90_000, hookTimeout: 60_000 } },
        ],
    },
});
