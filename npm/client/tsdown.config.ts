// The package's build: ESM and CommonJS for Node 22 and newer, each with its types. The wire types come from npm/shared,
// which isn't published, so they are bundled in, into the .d.ts too; the output imports nothing but Node's own modules.
import { defineConfig } from "tsdown";

export default defineConfig({
    entry: ["src/index.ts"],
    format: ["esm", "cjs"],
    platform: "node",
    target: "node22",
    dts: { tsc: { eager: true } },
    clean: true,
    deps: { onlyImport: [] },
});
