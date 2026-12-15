import { cloudflareTest } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";
import { FakeGitHub, FakeGoogleDrive, FakeOneDrive } from "./test/fake-accounts.ts";

export default defineConfig({
    plugins: [
        cloudflareTest({
            wrangler: { configPath: "../../wrangler.jsonc" },
            // Uploads go in parts above 6 MiB, of 5 MiB (R2's smallest part), so that small files test them. The server's
            // apps with Microsoft, Google and GitHub sign in to the accounts in memory of test/fake-accounts.ts.
            miniflare: {
                bindings: {
                    LEASE_SECONDS: "60",
                    UPLOAD_SINGLE_MAX_BYTES: String(6 * 1024 * 1024),
                    UPLOAD_PART_BYTES: String(5 * 1024 * 1024),
                    ...new FakeOneDrive().env(),
                    ...new FakeGoogleDrive().env(),
                    ...new FakeGitHub().env(),
                },
            },
        }),
    ],
    test: {
        setupFiles: ["./test/setup.ts"],
    },
});
