// The acestep-cpp plugin's move to a new release. `node --test "scripts/ci/*.test.ts"`, which CI's first job runs on every push.
import assert from "node:assert/strict";
import { test } from "node:test";
import { FILES, type Release, pinOf } from "./acestep-release.ts";

const release = (change: Partial<Release> = {}): Release => ({
    tag_name: "build-20270101-0123abc",
    assets: FILES.map((name, index) => ({ name, size: 1000 + index, digest: `sha256:${String(index).repeat(64)}` })),
    ...change,
});

test("a release is named by its tag, its commit, and each file's hash and size", () => {
    const pinned = pinOf(release());
    assert.equal(pinned.tag, "build-20270101-0123abc");
    assert.equal(pinned.commit, "0123abc");
    assert.deepEqual(pinned.files, FILES.map((name, index) => ({ name, sha256: String(index).repeat(64), size: 1000 + index })));
});

test("a file of the release that the plugin doesn't use is left out", () => {
    const whole = release();
    assert.deepEqual(pinOf({ ...whole, assets: [{ name: "source.zip", size: 1, digest: null }, ...whole.assets] }), pinOf(whole));
});

test("a release that lacks a file, or a file's hash, or that isn't one of the fork's builds, is refused", () => {
    const whole = release();
    for (const missing of FILES) {
        assert.throws(() => pinOf({ ...whole, assets: whole.assets.filter(asset => asset.name !== missing) }));
        assert.throws(() => pinOf({ ...whole, assets: whole.assets.map(asset => asset.name === missing ? { ...asset, digest: null } : asset) }));
    }
    assert.throws(() => pinOf(release({ tag_name: "v1.0" })));
});
