// The notes of one side's release (.github/workflows/release.yml): what changed for its users since its last release, as Claude tells it
// from the messages of the commits that changed what the side publishes (scripts/ci/versions.mjs), Dependabot's apart. What Claude is asked
// is in release-notes.md beside this file. Where Claude can't be reached or fails, the notes only link to the commits: a release never waits
// on its notes.
//
//     node scripts/ci/release-notes.ts <npm|dotnet> <commit>
//
// from the repository's root, with the history and the tags fetched, prints the notes of that commit's release, in Markdown. The link to
// the commits needs GITHUB_REPOSITORY (owner/name), which GitHub Actions sets.
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { SIDES, compare, newestOf, releasesOf, tagsOf } from "./versions.mjs";

/** A commit as the notes need it: who made it, what it says, and which files it changed. */
export interface Commit {
    author: string;
    message: string;
    files: string[];
}

/** One of versions.mjs's sides: whether it publishes a file. */
export interface Side {
    publishes: (path: string) => boolean;
}

/** A release, as versions.mjs gives them: its tag, its version as [major, minor, patch], and its commit. */
export interface Release {
    tag: string;
    version: number[];
    at: string;
}

/** Turns the commits' messages into notes, with the instructions it is given; null where it couldn't. */
export type Summariser = (instructions: string, changes: string) => string | null;

/** Dependabot's commits update packages alone, which the notes leave out. */
const DEPENDABOT = /^dependabot\b/;

/** The longest Claude may take over a release's notes. */
const SUMMARY_TIMEOUT_MS = 5 * 60 * 1000;

/** Room for git's and Claude's answers. */
const MAX_OUTPUT_BYTES = 1 << 26;

/** The commits that changed something the side publishes, Dependabot's left out. */
export function commitsFor(side: Side, commits: Commit[]): Commit[] {
    return commits.filter(commit => !DEPENDABOT.test(commit.author) && commit.files.some(path => side.publishes(path)));
}

/** The release before the one at `commit`: the side's newest older release, or, where `commit` is no release, its newest; null for none. */
export function previousRelease(releases: Release[], commit: string): Release | null {
    const current = releases.find(release => release.at === commit);
    return newestOf(current === undefined ? releases : releases.filter(release => compare(release.version, current.version) < 0));
}

/** What Claude is given: which release it is, and its commits' messages, oldest first. */
export function changesOf(release: string, commits: Commit[]): string {
    return [`Release: ${release}`, "Commits, oldest first:", ...commits.map(commit => `---\n${commit.message.trim()}`)].join("\n\n");
}

/** The notes of a release: the summary of its commits, or what stands for one, then where the commits are. */
export function notesOf(release: string, previous: Release | null, commits: Commit[], instructions: string, summarise: Summariser, compareUrl: string | null): string {
    const summary = previous === null ? "- The first release." : commits.length === 0 ? "- Dependency updates only." : summarise(instructions, changesOf(release, commits));
    const link = compareUrl === null ? null : `**Full changelog:** ${compareUrl}`;
    return [summary, link].filter(part => part !== null).join("\n\n");
}

/** Claude Code with no tools, from a folder with no project in it, so that it reads the commits and nothing else. */
export const askClaude: Summariser = (instructions, changes) => {
    try {
        const answer = execFileSync("claude", ["--print", "--output-format", "json", "--tools", "", "--no-session-persistence", "--system-prompt", instructions], {
            input: changes,
            cwd: tmpdir(),
            encoding: "utf8",
            timeout: SUMMARY_TIMEOUT_MS,
            maxBuffer: MAX_OUTPUT_BYTES,
        });
        const reply = JSON.parse(answer) as { is_error?: boolean; result?: unknown };
        if (reply.is_error === false && typeof reply.result === "string" && reply.result.trim() !== "") return reply.result.trim();
        console.error(`::warning::Claude didn't write the release notes: ${String(reply.result)}`);
    } catch (error) {
        console.error(`::warning::Claude didn't write the release notes: ${error instanceof Error ? error.message : String(error)}`);
    }
    return null;
};

function git(...args: string[]): string {
    return execFileSync("git", args, { encoding: "utf8", maxBuffer: MAX_OUTPUT_BYTES });
}

/** The commits after `since` up to `commit`, merges apart, oldest first. */
function commitsBetween(since: string, commit: string): Commit[] {
    const hashes = git("rev-list", "--reverse", "--no-merges", `${since}..${commit}`).split("\n").filter(hash => hash !== "");
    return hashes.map(hash => ({
        author: git("show", "--no-patch", "--format=%an", hash).trim(),
        message: git("show", "--no-patch", "--format=%B", hash),
        files: git("diff-tree", "--no-commit-id", "--name-only", "--no-renames", "-r", "-z", hash).split("\0").filter(path => path !== ""),
    }));
}

if (import.meta.main) {
    const [sideName = "", commit = ""] = process.argv.slice(2);
    const side = (SIDES as Record<string, Side | undefined>)[sideName];
    if (side === undefined || !/^[0-9a-f]{40}$/.test(commit)) throw new Error("Give the side and the commit, whole: node scripts/ci/release-notes.ts <npm|dotnet> <commit>.");
    const releases: Release[] = releasesOf(side, tagsOf(git("for-each-ref", "refs/tags", "--format=%(refname:strip=2) %(objectname) %(*objectname)")));
    const release = releases.find(release => release.at === commit)?.tag ?? commit;
    const previous = previousRelease(releases, commit);
    const commits = previous === null ? [] : commitsFor(side, commitsBetween(previous.at, commit));
    const repository = process.env.GITHUB_REPOSITORY;
    const compareUrl = previous === null || !repository ? null : `https://github.com/${repository}/compare/${previous.tag}...${release}`;
    const instructions = readFileSync(new URL("release-notes.md", import.meta.url), "utf8");
    console.log(notesOf(release, previous, commits, instructions, askClaude, compareUrl));
}
