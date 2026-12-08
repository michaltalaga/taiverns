import { cloudflareTest } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";

export default defineConfig({
    plugins: [
        cloudflareTest({
            wrangler: { configPath: "./wrangler.jsonc" },
            // Uploads go in parts above 6 MiB, of 5 MiB (R2's smallest part), so that small files test them.
            miniflare: { bindings: { ADMIN_KEY: "test-admin-key", LEASE_SECONDS: "60", UPLOAD_SINGLE_MAX_BYTES: String(6 * 1024 * 1024), UPLOAD_PART_BYTES: String(5 * 1024 * 1024) } },
        }),
    ],
    test: {
        setupFiles: ["./test/setup.ts"],
    },
});
