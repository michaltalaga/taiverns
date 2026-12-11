// What a release of live publishes, and as which versions. `node --test scripts/ci/*.test.mjs`, which CI's first job runs on every push.
import assert from "node:assert/strict";
import { test } from "node:test";
import { SIDES, seriesOf, tagsOf, versionFor } from "./versions.mjs";

const { npm, dotnet } = SIDES;
const tags = (...pairs) => new Map(pairs);
const changed = (...paths) => () => paths;

test("a side whose files changed takes the next patch of its series", () => {
    const released = tags(["npm-v0.1.1", "a"], ["npm-v0.1.2", "b"]);
    assert.equal(versionFor(npm, [0, 1], released, "c", changed("clients/npm/src/api.ts")), "0.1.3");
});

test("patches are counted as numbers", () => {
    const released = tags(["npm-v0.1.9", "a"], ["npm-v0.1.10", "b"]);
    assert.equal(versionFor(npm, [0, 1], released, "c", changed("clients/npm/src/api.ts")), "0.1.11");
});

test("what changed is counted from the side's newest release", () => {
    const released = tags(["dotnet-v0.1.2", "b"], ["dotnet-v0.1.1", "a"]);
    const sinceB = at => (at === "b" ? [] : ["clients/dotnet/Taiverns.Client/TaivernsClient.cs"]);
    assert.equal(versionFor(dotnet, [0, 1], released, "c", sinceB), null);
});

test("each side is released for its own files alone", () => {
    const released = tags(["npm-v0.1.1", "a"], ["dotnet-v0.1.1", "a"]);
    const elsewhere = changed("server/dashboard/src/app.tsx", "server/api/src/index.ts", "DESIGN.md", "package-lock.json", ".github/workflows/ci.yml");
    assert.equal(versionFor(npm, [0, 1], released, "b", elsewhere), null);
    assert.equal(versionFor(dotnet, [0, 1], released, "b", elsewhere), null);
    // The .NET build's own files at the top count as .NET's, and so do the kinds' contracts, which the worker carries.
    for (const file of ["workers/dotnet/Taiverns.Worker/Program.cs", "Directory.Build.props", "Taiverns.slnx", "kinds/image.generate.json"]) {
        const dotnetCode = changed(file);
        assert.equal(versionFor(npm, [0, 1], released, "b", dotnetCode), null);
        assert.notEqual(versionFor(dotnet, [0, 1], released, "b", dotnetCode), null);
    }
});

test("tests are released by neither side", () => {
    const released = tags(["npm-v0.1.1", "a"], ["dotnet-v0.1.1", "a"]);
    const testsAlone = changed("clients/npm/test/client.test.ts", "workers/dotnet/tests/Taiverns.Worker.Tests/PluginTests.cs");
    assert.equal(versionFor(npm, [0, 1], released, "b", testsAlone), null);
    assert.equal(versionFor(dotnet, [0, 1], released, "b", testsAlone), null);
});

test("the wire types the npm client bundles release it", () => {
    const released = tags(["npm-v0.1.1", "a"], ["dotnet-v0.1.1", "a"]);
    assert.notEqual(versionFor(npm, [0, 1], released, "b", changed("server/shared/src/index.ts")), null);
    assert.equal(versionFor(dotnet, [0, 1], released, "b", changed("server/shared/src/index.ts")), null);
});

test("a side's version.txt changed releases it, and a new series starts at its .0", () => {
    const released = tags(["npm-v0.1.4", "a"]);
    assert.equal(versionFor(npm, [0, 2], released, "b", changed(npm.versionFile)), "0.2.0");
    assert.equal(versionFor(npm, [1, 0], released, "b", changed(npm.versionFile)), "1.0.0");
});

test("a series below the newest release is refused", () => {
    const released = tags(["npm-v0.2.0", "a"]);
    assert.throws(() => versionFor(npm, [0, 1], released, "b", changed("clients/npm/src/api.ts")));
});

test("a commit a side has released already is not released again", () => {
    const released = tags(["npm-v0.1.3", "c"]);
    assert.equal(versionFor(npm, [0, 1], released, "c", changed("clients/npm/src/api.ts")), null);
});

test("a side with no release yet starts its series at .0", () => {
    assert.equal(versionFor(npm, [0, 1], tags(), "a", changed()), "0.1.0");
});

test("the releases of before, both sides', count for each, and each side's own for it alone", () => {
    const released = tags(["v0.1.0", "a"], ["dotnet-v0.1.5", "b"]);
    assert.equal(versionFor(npm, [0, 1], released, "c", changed("clients/npm/src/api.ts")), "0.1.1");
    assert.equal(versionFor(dotnet, [0, 1], released, "c", changed("clients/dotnet/Taiverns.Client/TaivernsClient.cs")), "0.1.6");
});

test("tags that are no release of the side don't count", () => {
    const released = tags(["npm-v0.1.2", "a"], ["npm-v0.1.7-beta.1", "b"], ["dotnet-v0.1.9", "b"], ["latest", "b"]);
    assert.equal(versionFor(npm, [0, 1], released, "c", changed("clients/npm/src/api.ts")), "0.1.3");
});

test("version.txt holds two numbers, with comments around them", () => {
    assert.deepEqual(seriesOf("# The first two numbers.\n0.1\n", "version.txt"), [0, 1]);
    assert.deepEqual(seriesOf("  12.30  \r\n", "version.txt"), [12, 30]);
    for (const wrong of ["", "1", "0.1.2", "v0.1", "01.1", "0.1\n0.2", "# only a comment"]) assert.throws(() => seriesOf(wrong, "version.txt"), wrong);
});

test("an annotated tag counts at the commit it points at", () => {
    const listed = tagsOf("v0.1.0 1111 \nnpm-v0.1.1 2222 3333\n");
    assert.equal(listed.get("v0.1.0"), "1111");
    assert.equal(listed.get("npm-v0.1.1"), "3333");
});
