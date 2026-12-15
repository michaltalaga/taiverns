// Join links and pairing, as the dashboard shows them: how a machine gets a peon key of its own, with no key copied to
// it (CONTEXT.md, decision 38). And the peon itself, downloaded for the machine's system, as the .NET tool (CONTEXT.md,
// decision 40), or as the Docker image (CONTEXT.md, decision 46); and taiverns mcp, the quest giver an agent posts with,
// which comes in the same program (CONTEXT.md, decision 58).

import type { JoinLink } from "@taiverns/shared";

/** tAIverns' repository, whose code every server and peon runs: the sign-in page links to it. */
export const REPOSITORY = "https://github.com/michaltalaga/taiverns";

/**
 * The repository's releases, where each release carries the worker as one executable per OS and CPU. The files keep their
 * names from one release to the next, so `latest/download/<file>` always gives the newest (.github/workflows/release.yml).
 */
export const RELEASES = `${REPOSITORY}/releases`;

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

/**
 * The .NET tool, the same peon for a machine with the .NET SDK 10 or newer: installed once as the command `taiverns`, or
 * fetched and run by `dnx` each time, with nothing installed.
 */
export interface DotnetTool {
    readonly installed: boolean;
}

export const DOTNET_TOOLS = { install: { installed: true }, run: { installed: false } } as const satisfies Record<string, DotnetTool>;

/** The .NET tool's package on NuGet. */
export const TOOL_PACKAGE = "Taiverns.Worker";

export const toolInstallCommand = `dotnet tool install -g ${TOOL_PACKAGE}`;
export const toolUpdateCommand = `dotnet tool update -g ${TOOL_PACKAGE}`;

/** The Docker image, on GitHub's registry, as each .NET release's version and as `latest` (.github/workflows/release.yml). */
export const IMAGE = "ghcr.io/michaltalaga/taiverns/worker";

/** What gets the newest image. */
export const imagePullCommand = `docker pull ${IMAGE}`;

/**
 * The Docker image, for a machine with Docker, with the machine's GPU handed to the container: NVIDIA's through the NVIDIA
 * Container Toolkit, which Docker Desktop on Windows has; AMD's and Intel's as their devices, which Linux alone has.
 */
export interface DockerGpu {
    /** The GPU, as people name it. */
    readonly gpu: string;
    /** What hands it to the container. */
    readonly flags: string;
}

export const DOCKER_GPUS = {
    nvidia: { gpu: "an NVIDIA GPU", flags: "--gpus all" },
    other: { gpu: "an AMD or Intel GPU, on Linux", flags: "--device /dev/dri" },
} as const satisfies Record<string, DockerGpu>;

/** Every GPU a container is handed, in the order a person picks among them. */
export const ALL_DOCKER_GPUS: readonly DockerGpu[] = Object.values(DOCKER_GPUS);

/** How a machine gets the peon: one of the executables, the .NET tool, or the Docker image with the machine's GPU. */
export type PeonWay = WorkerDownload | DotnetTool | DockerGpu;

export function isDownload(way: PeonWay): way is WorkerDownload {
    return "file" in way;
}

export function isDotnetTool(way: PeonWay): way is DotnetTool {
    return "installed" in way;
}

export function isDocker(way: PeonWay): way is DockerGpu {
    return "flags" in way;
}

/** The volume a container keeps the peon's key, model cache and engines in, so that starting it again finds them. */
export const VOLUME = "taiverns";

/** Inside a container, localhost is the container's own: a server on this machine's localhost is host.docker.internal there. */
const LOCAL_SERVER = /\bhttps?:\/\/(?:localhost|127\.0\.0\.1|\[::1\])(?=[:/]|$)/g;
export const HOST_FROM_CONTAINER = "host.docker.internal";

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
 * What to run on the machine: taiverns with these arguments. With a download, from the file in the Downloads folder,
 * allowed to run first where the system asks for that; with the .NET tool installed, or no way given, as `taiverns`, its
 * command; with the tool run by `dnx`, after `--`, without which dnx takes the worker's options as its own. With the Docker
 * image, in a container handed the GPU, named after the machine as the peon's key is, keeping what the peon keeps in a
 * volume, and with its page published to this machine alone; a server on this machine's localhost is reached from inside it.
 */
export function taivernsCommand(args: string, way?: PeonWay | null): string {
    if (way == null) return `taiverns ${args}`;
    if (isDotnetTool(way)) return way.installed ? `taiverns ${args}` : `dnx ${TOOL_PACKAGE} -- ${args}`;
    if (isDocker(way)) {
        const fromContainer = args.replace(LOCAL_SERVER, (server) => server.replace(/\/\/.*$/, `//${HOST_FROM_CONTAINER}`));
        const hostFlag = fromContainer === args ? "" : ` --add-host ${HOST_FROM_CONTAINER}:host-gateway`;
        return `docker run -it --rm ${way.flags} -h $(hostname) -v ${VOLUME}:/data -p 127.0.0.1:8790:8790${hostFlag} ${IMAGE} ${fromContainer}`;
    }
    const download = way;
    if (download.windows) return `cd ~\\Downloads; .\\${download.file} ${args}`;
    const allowed = [`chmod +x ${download.file}`, ...(download.quarantined ? [`xattr -c ${download.file}`] : [])];
    return ["cd ~/Downloads", ...allowed, `./${download.file} ${args}`].join(" && ");
}

/** Where to type the command, for the person who has never opened one. */
export function terminalOf(way?: PeonWay | null): string {
    return way != null && isDownload(way) && way.windows ? "PowerShell" : "a terminal";
}

/** A join link: the server's address, with the code after the #, so that a browser that opens it never sends the code to the server. */
export function joinLink(origin: string, code: string): string {
    return `${origin}/#/join/${encodeURIComponent(code)}`;
}

/** What to run on the machine that joins with a link. */
export function joinCommand(link: string, way?: PeonWay | null): string {
    return taivernsCommand(`worker join ${link}`, way);
}

/** What to run on a machine to pair it: with no key, the peon asks the server for a pairing and shows its code. */
export function pairCommand(origin: string, way?: PeonWay | null): string {
    return taivernsCommand(`worker --server ${origin}`, way);
}

/**
 * How a machine gets taiverns mcp: the program downloaded, or the .NET tool. Not the Docker image, which would keep the
 * loot inside the container, where no agent's folder is.
 */
export type McpWay = WorkerDownload | DotnetTool;

/** The port taiverns mcp serves on, as the README has it: any port free on the machine does as well. */
export const MCP_PORT = 8791;

/**
 * What starts taiverns mcp for a tAIvern: a server of its own on the agent's machine, which every agent's session there
 * shares, posting with a quest giver key's connection string. As it starts, it prints the line that adds it to Claude Code.
 */
export function mcpCommand(connection: string, way?: McpWay | null): string {
    return taivernsCommand(`mcp --port ${MCP_PORT} --url '${connection}'`, way);
}

export type JoinLinkState = "unused" | "used" | "expired";

/** Whether a join link still works, was used by a machine, or expired unused. */
export function joinLinkState(link: JoinLink, now: number): JoinLinkState {
    if (link.usedAt !== null) return "used";
    return Date.parse(link.expiresAt) <= now ? "expired" : "unused";
}
