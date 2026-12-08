// What the dashboard's footer says of the build it was made from (src/components/footer.tsx), read off git when the dashboard is built or
// served (vite.config.ts), and written into the page there.

import { execFileSync } from "node:child_process";

/** What the build's mark is worked out from. */
export interface BuildFacts {
    /** The commit it is built from, short (`git rev-parse --short HEAD`); null where nothing can say. */
    readonly commit: string | null;
    /** The date and time of that commit, yyyy-MM-dd HH:mm, in the commit's own time zone, so that every machine says the same; null where git cannot say. */
    readonly date: string | null;
    /** Whether the server's folder holds changes not committed, so that the build is not quite the commit's. */
    readonly modified: boolean;
    /** Whether the dev server serves the dashboard, rather than a build of it. */
    readonly served: boolean;
}

/**
 * The build's mark: its commit, with "-dirty" where the server's folder held changes not committed then, as `git describe --dirty` says
 * it, and "-dev" while the dev server serves it, whose code changes as it is edited, so that the commit is only where it started. Empty
 * where nothing can be said: the page then has no footer.
 */
export function buildLabel({ commit, modified, served }: BuildFacts): string {
    if (served) return commit === null ? "dev" : `${commit}-dev`;
    if (commit === null) return "";
    return modified ? `${commit}-dirty` : commit;
}

/** The facts of the build of the server in `folder` (the dashboard, the API and what they share), read off git. */
export function readBuildFacts(folder: string, served: boolean): BuildFacts {
    // Git is run with no shell between, so that no shell reads its arguments: Windows' would take the date's %…% for its variables.
    const git = (...args: string[]): string | null => {
        try {
            return execFileSync("git", args, { cwd: folder, stdio: ["ignore", "pipe", "ignore"] }).toString().trim() || null;
        } catch {
            return null;
        }
    };
    // Cloudflare's Workers Builds names the commit it builds, should its copy of the repository hold no git history to ask.
    const commit = git("rev-parse", "--short", "HEAD") ?? (process.env.WORKERS_CI_COMMIT_SHA?.slice(0, 7) || null);
    // %cd is the committer's date: `format:` keeps the commit's own time zone, where `format-local:` would take the machine's. Without
    // --no-show-signature, a user's own git settings could add lines to it.
    const date = git("log", "-1", "--no-show-signature", "--date=format:%Y-%m-%d %H:%M", "--format=%cd");
    return { commit, date, modified: !served && commit !== null && (git("status", "--porcelain", "--", ".") ?? "") !== "", served };
}
