// Join links and pairing, as the dashboard shows them: how a machine gets a peon key of its own, with no key copied to
// it (CONTEXT.md, decision 38). And the peon itself, downloaded for the machine's system (CONTEXT.md, decision 40).

import type { JoinLink } from "@taiverns/shared";

/**
 * The repository's releases, where each release carries the worker as one executable per OS and CPU. The files keep their
 * names from one release to the next, so `latest/download/<file>` always gives the newest (.github/workflows/release.yml).
 */
export const RELEASES = "https://github.com/michaltalaga/taiverns/releases";

/** One of the worker's executables: the system it runs on, as people name it, and its file on a release. */
export interface WorkerDownload {
    readonly system: string;
    readonly file: string;
    /** Run from PowerShell; the others run from a POSIX shell, once the file is allowed to run. */
    readonly windows: boolean;
    /** macOS won't run a file from the browser that isn't notarized until its quarantine is lifted. */
    readonly quarantined: boolean;
}

export const DOWNLOADS = {
    windows: { system: "Windows", file: "taiverns-win-x64.exe", windows: true, quarantined: false },
    mac: { system: "macOS (Apple silicon)", file: "taiverns-osx-arm64", windows: false, quarantined: true },
    linux: { system: "Linux", file: "taiverns-linux-x64", windows: false, quarantined: false },
    linuxArm: { system: "Linux on ARM", file: "taiverns-linux-arm64", windows: false, quarantined: false },
} as const satisfies Record<string, WorkerDownload>;

/** Every download, in the order a person picks among them. */
export const ALL_DOWNLOADS: readonly WorkerDownload[] = Object.values(DOWNLOADS);

/** Where the newest release's file is. */
export function downloadUrl(download: WorkerDownload): string {
    return `${RELEASES}/latest/download/${download.file}`;
}

/**
 * The download for the system the browser runs on, as far as it says: its platform where it gives one (Chromium's
 * `navigator.userAgentData`), else its user agent. None for a phone or a tablet, which runs no peon, or a system it can't tell.
 */
export function downloadFor(platform: string | undefined, userAgent: string): WorkerDownload | null {
    const said = `${platform ?? ""} ${userAgent}`;
    if (/Android|iPhone|iPad|iPod|CrOS|Chrome OS/.test(said)) return null;
    if (/Windows|Win32|Win64/.test(said)) return DOWNLOADS.windows;
    if (/Mac|macOS/.test(said)) return DOWNLOADS.mac;
    if (/Linux/.test(said)) return /aarch64|arm64|armv8/i.test(said) ? DOWNLOADS.linuxArm : DOWNLOADS.linux;
    return null;
}

/**
 * What to run on the machine: the worker with these arguments. With a download, from the file in the Downloads folder,
 * allowed to run first where the system asks for that; with none, as `taiverns`, the command of the .NET tool.
 */
export function peonCommand(args: string, download?: WorkerDownload | null): string {
    if (download == null) return `taiverns ${args}`;
    if (download.windows) return `cd ~\\Downloads; .\\${download.file} ${args}`;
    const allowed = [`chmod +x ${download.file}`, ...(download.quarantined ? [`xattr -c ${download.file}`] : [])];
    return ["cd ~/Downloads", ...allowed, `./${download.file} ${args}`].join(" && ");
}

/** Where to type the command, for the person who has never opened one. */
export function terminalOf(download?: WorkerDownload | null): string {
    return download?.windows ? "PowerShell" : "a terminal";
}

/** A join link: the server's address, with the code after the #, so that a browser that opens it never sends the code to the server. */
export function joinLink(origin: string, code: string): string {
    return `${origin}/#/join/${encodeURIComponent(code)}`;
}

/** What to run on the machine that joins with a link. */
export function joinCommand(link: string, download?: WorkerDownload | null): string {
    return peonCommand(`worker join ${link}`, download);
}

/** What to run on a machine to pair it: with no key, the peon asks the server for a pairing and shows its code. */
export function pairCommand(origin: string, download?: WorkerDownload | null): string {
    return peonCommand(`worker --server ${origin}`, download);
}

export type JoinLinkState = "unused" | "used" | "expired";

/** Whether a join link still works, was used by a machine, or expired unused. */
export function joinLinkState(link: JoinLink, now: number): JoinLinkState {
    if (link.usedAt !== null) return "used";
    return Date.parse(link.expiresAt) <= now ? "expired" : "unused";
}
