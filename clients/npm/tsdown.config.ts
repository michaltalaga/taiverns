// The package's build: ESM and CommonJS for Node 26 and newer, each with its types. The wire types come from server/shared,
// which isn't published, so they are bundled in, into the .d.ts too; the output imports nothing but Node's own modules.
// Direct transfer's werift packages are bundled too: they are CommonJS and require Node's modules without `node:`, which
// the build adds, and they log through `debug`, which is left out (src/transfer/no-debug.ts).
import { fileURLToPath } from "node:url";
import { defineConfig } from "tsdown";

export default defineConfig({
    entry: ["src/index.ts"],
    format: ["esm", "cjs"],
    platform: "node",
    target: "node26",
    dts: { tsc: { eager: true } },
    clean: true,
    deps: { onlyImport: [] },
    nodeProtocol: true,
    alias: { debug: fileURLToPath(new URL("src/transfer/no-debug.ts", import.meta.url)) },
});
