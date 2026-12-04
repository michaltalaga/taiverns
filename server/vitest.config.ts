import { cloudflareTest } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";

export default defineConfig({
    plugins: [
        cloudflareTest({
            wrangler: { configPath: "./wrangler.jsonc" },
            miniflare: { bindings: { ADMIN_KEY: "test-admin-key", LEASE_SECONDS: "60" } },
        }),
    ],
    test: {
        setupFiles: ["./test/setup.ts"],
    },
});
