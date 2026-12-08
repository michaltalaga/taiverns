// The build the footer names: how its mark is made from the commit, whether the folder held changes, and whether the dev server serves it.

import { describe, expect, it } from "vitest";
import { type BuildFacts, buildLabel } from "../build-facts";

describe("the build's mark", () => {
    const commit = "abc1234";
    const built: BuildFacts = { commit, date: "2001-02-03 04:05", modified: false, served: false };
    const dirty = buildLabel({ ...built, modified: true });
    const served = buildLabel({ ...built, served: true });

    it("names a build by its commit", () => {
        expect(buildLabel(built)).toBe(commit);
    });

    it("tells a build of a folder with changes not committed from the commit's own", () => {
        expect([dirty.startsWith(commit), dirty === buildLabel(built)]).toEqual([true, false]);
    });

    it("tells what the dev server serves from any build, changes or none", () => {
        expect([served.startsWith(commit), served === buildLabel(built), served === dirty, buildLabel({ ...built, served: true, modified: true })]).toEqual([true, false, false, served]);
    });

    it("is the same whatever the date of the commit", () => {
        const dates = ["2001-02-03 04:05", "2004-05-06 07:08", null];
        expect(dates.map((date) => buildLabel({ ...built, date }))).toEqual(dates.map(() => commit));
    });

    it("gives a build nothing can name no mark, so no footer, while the dev server still says what it serves", () => {
        expect([buildLabel({ ...built, commit: null }), buildLabel({ ...built, commit: null, served: true }) !== ""]).toEqual(["", true]);
    });
});
