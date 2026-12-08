// The dashboard's build. `npm run build` writes dist/, which the Cloudflare Worker serves (server/api/wrangler.jsonc,
// "assets"). `npm run dev` serves the dashboard with live reload and sends its API calls to `wrangler dev` on :8787.

import preact from "@preact/preset-vite";
import { defineConfig } from "vite";

const api = process.env.TAIVERNS_URL ?? "http://localhost:8787";

export default defineConfig({
    plugins: [preact()],
    build: { outDir: "dist", emptyOutDir: true },
    server: { proxy: { "/me": api, "/accounts": api, "/pools": { target: api, ws: true } } },
});
