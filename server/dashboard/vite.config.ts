// The dashboard's build. `npm run build` writes dist/, which the Cloudflare Worker serves (wrangler.jsonc's "assets", at
// the top of the repository). `npm run dev` serves the dashboard with live reload and sends its API calls to `wrangler dev` on :8787.

import path from "node:path";
import preact from "@preact/preset-vite";
import { defineConfig } from "vite";
import { buildLabel, readBuildFacts } from "./build-facts";

const api = process.env.TAIVERNS_TEST_SERVER ?? "http://localhost:8787";

export default defineConfig(({ command }) => {
    // The build the footer names (src/components/footer.tsx): the server's folder, which the dashboard is deployed with.
    const build = readBuildFacts(path.resolve(import.meta.dirname, ".."), command === "serve");
    return {
        plugins: [preact()],
        define: { __BUILD_LABEL__: JSON.stringify(buildLabel(build)), __BUILD_DATE__: JSON.stringify(build.date) },
        build: { outDir: "dist", emptyOutDir: true },
        server: { proxy: { "/me": api, "/accounts": api, "/pools": { target: api, ws: true } } },
    };
});
