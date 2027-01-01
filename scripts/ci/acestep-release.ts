// Moves the acestep-cpp plugin to the newest release of our fork of acestep.cpp, which builds the original's newest code every day
// (CONTEXT.md, decision 86): writes the plugin's release.json, which names the release and each of its files by the sha256 and the size that
// GitHub gives them. .github/workflows/acestep-release.yml runs it every day.
//
//     node scripts/ci/acestep-release.ts
//
// from the repository's root. It changes nothing where the plugin names the newest release already, and fails where that release lacks a file
// the plugin needs. GH_TOKEN, where it is set, is sent to GitHub, which answers more often to those it knows.
import { readFileSync, writeFileSync } from "node:fs";

const FORK = "michaltalaga/acestep.cpp";

const PINNED = "workers/dotnet/Taiverns.Worker/Plugins/AcestepCpp/release.json";

/** The files the plugin names (AcestepCppPlugin.PinnedRelease). */
export const FILES = ["acestep-windows-x64-cuda13.zip", "acestep-windows-x64-vulkan.zip", "acestep-linux-x64-cuda13.tar.gz", "acestep-linux-x64-vulkan.tar.gz"];

/** The fork's tags: the day of the original's commit, and the commit. */
const TAG = /^build-\d{8}-([0-9a-f]{7,40})$/;

const DIGEST = /^sha256:([0-9a-f]{64})$/;

/** A release, as GitHub's API gives it, what is read of it. */
export interface Release {
    tag_name: string;
    assets: { name: string; size: number; digest: string | null }[];
}

/** A release as the plugin names it. */
export interface Pinned {
    tag: string;
    commit: string;
    files: { name: string; sha256: string; size: number }[];
}

/** What the plugin is to name of a release; throws where the release isn't one it can use. */
export function pinOf(release: Release): Pinned {
    const commit = TAG.exec(release.tag_name)?.[1];
    if (commit === undefined) throw new Error(`${release.tag_name} isn't a tag of the fork's builds.`);
    const files = FILES.map(name => {
        const asset = release.assets.find(other => other.name === name);
        const sha256 = DIGEST.exec(asset?.digest ?? "")?.[1];
        if (asset === undefined || sha256 === undefined) throw new Error(`${release.tag_name} has no ${name} with a sha256.`);
        return { name, sha256, size: asset.size };
    });
    return { tag: release.tag_name, commit, files };
}

async function newest(): Promise<Release> {
    const token = process.env["GH_TOKEN"];
    const response = await fetch(`https://api.github.com/repos/${FORK}/releases/latest`, { headers: { accept: "application/vnd.github+json", ...(token ? { authorization: `Bearer ${token}` } : {}) } });
    if (!response.ok) throw new Error(`GitHub answered ${response.status} when asked for ${FORK}'s newest release.`);
    return await response.json() as Release;
}

if (import.meta.main) {
    const pinned = `${JSON.stringify(pinOf(await newest()), null, 2)}\n`;
    const moved = readFileSync(PINNED, "utf8") !== pinned;
    if (moved) writeFileSync(PINNED, pinned);
    console.log(`${(JSON.parse(pinned) as Pinned).tag}: ${moved ? "the plugin is moved to it" : "the plugin names it already"}.`);
}
