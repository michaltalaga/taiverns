// What a release of the branch live publishes, and as which versions (.github/workflows/release.yml). npm and .NET are released apart, each
// when something of its own changed since its last release:
//   - npm: @taiverns/client, from clients/npm and the wire types it bundles (server/shared);
//   - .NET: the NuGet packages, and the worker as a .NET tool and as executables, from clients/dotnet and workers/dotnet, with the solution
//     and the build's settings at the top, and the kinds' contracts (kinds/), which the worker carries;
// their tests apart. Each side's version is the two numbers of its version.txt and the next patch after its last release that has them.
// Its releases are the tags the release makes, npm-v1.2.3 and dotnet-v1.2.3, and the v1.2.3 of before, which both sides had.
//
//     node scripts/ci/versions.mjs <commit>
//
// from the repository's root, with the history and the tags fetched, says what to release of that commit, and gives the workflow `npm` and
// `dotnet`: each the version to release, or empty for none.
import { execFileSync } from "node:child_process";
import { appendFileSync, readFileSync } from "node:fs";

/** The sides released apart: where each one's version.txt is, the prefix of its tags, and which changed files it publishes. */
export const SIDES = {
    npm: { versionFile: "clients/npm/version.txt", tagPrefix: "npm-v", publishes: path => /^(clients\/npm|server\/shared)\/(?!test\/)/.test(path) },
    dotnet: {
        versionFile: "clients/dotnet/version.txt",
        tagPrefix: "dotnet-v",
        publishes: path => /^(clients|workers)\/dotnet\/(?!tests\/)|^Taiverns\.slnx$|^Directory\.Build\.props$|^kinds\/[^/]+\.json$/.test(path),
    },
};

const number = "(0|[1-9]\\d*)";

/** The series a version.txt names, such as 0.1: its one line that is neither empty nor a comment. */
export function seriesOf(text, file) {
    const lines = text.split("\n").map(line => line.trim()).filter(line => line !== "" && !line.startsWith("#"));
    const match = lines.length === 1 ? new RegExp(`^${number}\\.${number}$`).exec(lines[0]) : null;
    if (match === null) throw new Error(`${file} must hold two numbers, such as 0.1, on a line of their own.`);
    return [Number(match[1]), Number(match[2])];
}

/** Each tag and the commit it points at, from `git for-each-ref`'s lines of a name, an object and, for an annotated tag, its commit. */
export function tagsOf(listing) {
    const tags = new Map();
    for (const line of listing.split("\n")) {
        const [name, object, commit] = line.trim().split(" ");
        if (name && object) tags.set(name, commit || object);
    }
    return tags;
}

/** The version a tag releases of a side, as [major, minor, patch], or null for a tag that is none of its releases. */
function releaseOf(tag, side) {
    for (const prefix of [side.tagPrefix, "v"]) {
        const match = new RegExp(`^${prefix}${number}\\.${number}\\.${number}$`).exec(tag);
        if (match) return [Number(match[1]), Number(match[2]), Number(match[3])];
    }
    return null;
}

/** Orders versions, [major, minor] or [major, minor, patch]: below 0 where a is older than b, above where newer. */
export const compare = (a, b) => a[0] - b[0] || a[1] - b[1] || (a[2] ?? 0) - (b[2] ?? 0);

/** A side's releases among the tags: each one's tag, its version as [major, minor, patch], and the commit it is. */
export function releasesOf(side, tags) {
    return [...tags].map(([tag, at]) => ({ tag, version: releaseOf(tag, side), at })).filter(release => release.version !== null);
}

/** The newest of some releases, or null for none. */
export function newestOf(releases) {
    return releases.reduce((newest, release) => (newest === null || compare(release.version, newest.version) > 0 ? release : newest), null);
}

/**
 * The version to release `commit` as on one side, or null where there is nothing to: it is out already, or nothing the side publishes
 * changed since its last release. `changedSince(commit)` gives the paths that changed between that commit and the one to release.
 */
export function versionFor(side, series, tags, commit, changedSince) {
    const releases = releasesOf(side, tags);
    if (releases.some(release => release.at === commit)) return null;
    const last = newestOf(releases);
    if (last !== null) {
        if (compare(series, last.version.slice(0, 2)) < 0) throw new Error(`${side.versionFile} says ${series.join(".")}, but ${last.version.join(".")} is out already.`);
        if (!changedSince(last.at).some(side.publishes)) return null;
    }
    const patches = releases.filter(release => release.version[0] === series[0] && release.version[1] === series[1]).map(release => release.version[2]);
    return [...series, patches.length === 0 ? 0 : Math.max(...patches) + 1].join(".");
}

if (import.meta.main) {
    const commit = process.argv[2] ?? "";
    if (!/^[0-9a-f]{40}$/.test(commit)) throw new Error("Give the commit to release, whole: node scripts/ci/versions.mjs <commit>.");
    const git = (...args) => execFileSync("git", args, { encoding: "utf8", maxBuffer: 1 << 28 });
    const tags = tagsOf(git("for-each-ref", "refs/tags", "--format=%(refname:strip=2) %(objectname) %(*objectname)"));
    const changedSince = at => git("diff", "--name-only", "--no-renames", "--no-relative", "-z", at, commit).split("\0").filter(path => path !== "");
    const versions = Object.entries(SIDES).map(([name, side]) => [name, versionFor(side, seriesOf(readFileSync(side.versionFile, "utf8"), side.versionFile), tags, commit, changedSince)]);
    const said = versions.map(([name, version]) => `- ${name}: ${version ?? "nothing new"}`).join("\n");
    console.log(said);
    const { GITHUB_OUTPUT, GITHUB_STEP_SUMMARY } = process.env;
    if (GITHUB_STEP_SUMMARY) appendFileSync(GITHUB_STEP_SUMMARY, `### What is released of ${commit}\n\n${said}\n`);
    if (GITHUB_OUTPUT) appendFileSync(GITHUB_OUTPUT, versions.map(([name, version]) => `${name}=${version ?? ""}\n`).join(""));
}
