// How a machine gets taiverns, the one program that is both the peon and taiverns mcp: every way it is published, side
// by side, as tabs (CONTEXT.md, decisions 40, 46 and 58). Inviting a peon offers every way; a new quest giver key, for
// taiverns mcp, every way but the Docker image.

import { useState } from "preact/hooks";
import { ALL_DOCKER_GPUS, ALL_DOWNLOADS, DOCKER_GPUS, type DockerGpu, DOTNET_TOOLS, type DotnetTool, downloadFor, downloadUrl, IMAGE, imagePullCommand, isDotnetTool, isDownload, type McpWay, type PeonWay, toolInstallCommand, toolUpdateCommand, VOLUME, type WorkerDownload } from "../peon-links";
import { Copy } from "./ui";

/** What was chosen within the tabs that choose: the system of the file to download, and the GPU handed to a container. */
interface WithinTabs {
    readonly download: WorkerDownload | null;
    readonly gpu: DockerGpu;
}

/** One of the ways to get taiverns, as a tab: which way it comes to, given what was chosen within the tabs. */
export interface WayTab<W extends PeonWay> {
    readonly label: string;
    readonly way: (within: WithinTabs) => W | null;
}

const DOWNLOAD_TAB: WayTab<WorkerDownload> = { label: "Download it", way: (within) => within.download };
const INSTALL_TAB: WayTab<DotnetTool> = { label: "Install it with .NET", way: () => DOTNET_TOOLS.install };
const RUN_TAB: WayTab<DotnetTool> = { label: "Run it with .NET", way: () => DOTNET_TOOLS.run };
const DOCKER_TAB: WayTab<DockerGpu> = { label: "Run it with Docker", way: (within) => within.gpu };

/** Every way to get the peon. */
export const PEON_TABS: readonly WayTab<PeonWay>[] = [DOWNLOAD_TAB, INSTALL_TAB, RUN_TAB, DOCKER_TAB];

/** Every way to get taiverns mcp. */
export const MCP_TABS: readonly WayTab<McpWay>[] = [DOWNLOAD_TAB, INSTALL_TAB, RUN_TAB];

/**
 * How the machine gets taiverns: the tab picked, and what was chosen within the tabs that choose. The download is for the
 * browser's own system to start with, and the image for an NVIDIA GPU; each is kept while another tab is picked, so that
 * going back to it finds it again.
 */
export interface WayChoice<W extends PeonWay> extends WithinTabs {
    readonly tab: WayTab<W>;
}

/** The choice among these tabs, the first picked to start with. */
export function useWayChoice<W extends PeonWay>(tabs: readonly WayTab<W>[]): [WayChoice<W>, (choice: WayChoice<W>) => void] {
    return useState<WayChoice<W>>(() => ({ tab: tabs[0]!, download: downloadFor((navigator as Navigator & { userAgentData?: { platform?: string } }).userAgentData?.platform, navigator.userAgent), gpu: DOCKER_GPUS.nvidia }));
}

export function wayOf<W extends PeonWay>(choice: WayChoice<W>): W | null {
    return choice.tab.way(choice);
}

/** These ways to get taiverns, side by side. <code>what</code> names it in the words around them: "the peon", say. */
export function GetTaiverns<W extends PeonWay>({ tabs, what, choice, onChoose }: { tabs: readonly WayTab<W>[]; what: string; choice: WayChoice<W>; onChoose: (choice: WayChoice<W>) => void }) {
    const way: PeonWay | null = wayOf(choice);
    return (
        <div class="get-peon">
            <div class="filters" role="group" aria-label={`How to get ${what}`}>
                {tabs.map((tab) => (
                    <button key={tab.label} type="button" class={tab === choice.tab ? "filter filter-current" : "filter"} aria-pressed={tab === choice.tab} onClick={() => onChoose({ ...choice, tab })}>
                        {tab.label}
                    </button>
                ))}
            </div>
            {way === null || isDownload(way)
                ? <DownloadIt what={what} download={way} onChoose={(download) => onChoose({ ...choice, download })} />
                : isDotnetTool(way)
                ? <DotnetIt what={what} tool={way} />
                : <DockerPeon gpu={way} onChoose={(gpu) => onChoose({ ...choice, gpu })} />}
        </div>
    );
}

/** The Docker image: the machine's GPU to hand the container, and the others to choose instead. */
function DockerPeon({ gpu, onChoose }: { gpu: DockerGpu; onChoose: (gpu: DockerGpu) => void }) {
    const others = ALL_DOCKER_GPUS.filter((other) => other !== gpu);
    return (
        <div class="download-peon">
            <p class="small">
                For a machine with Docker and {gpu.gpu}. The command below fetches the image, <code>{IMAGE}</code>, and keeps the peon's key, its models and its engine in the volume <code>{VOLUME}</code>, so that it starts again with them.
            </p>
            <p class="small muted">
                {gpu === DOCKER_GPUS.nvidia
                    ? "On Linux, Docker needs the NVIDIA Container Toolkit to hand it to the container. On Windows, download the peon instead: Docker Desktop hands a container the GPU for CUDA alone, which stable-diffusion.cpp doesn't build for Linux, so its engine would run on the CPU."
                    : "The container gets the GPU's devices, in /dev/dri, which only Linux has."} On a Mac, Docker hands a container no GPU: download the peon for macOS instead. For another GPU: {others.map((other, index) => (
                        <span key={other.flags}>
                            {index > 0 && " · "}
                            <button type="button" class="link-button" onClick={() => onChoose(other)}>
                                {other.gpu}
                            </button>
                        </span>
                    ))}
            </p>
            <p class="small muted">
                Once it has its key, the same command with <code>worker</code> alone after the image starts it again, and with <code>-d --restart unless-stopped</code> in place of <code>-it --rm</code> Docker keeps it running. Its page is at http://localhost:8790 while it runs. Later, <code>{imagePullCommand}</code> gets the newest.
            </p>
        </div>
    );
}

/** The .NET tool: what installs it, or, run by dnx, nothing to do before the command. */
function DotnetIt({ what, tool }: { what: string; tool: DotnetTool }) {
    if (!tool.installed) {
        return (
            <div class="download-peon">
                <p class="small">
                    For a machine with the .NET SDK 10 or newer, and nothing to install: <code>dnx</code> fetches {what} from NuGet the first time, once you say yes, and runs it. The command below starts with it, and so does starting it again later.
                </p>
            </div>
        );
    }
    return (
        <div class="download-peon">
            <p class="small">
                For a machine with the .NET SDK 10 or newer. Open a terminal there and install {what}, as the command <code>taiverns</code>:
            </p>
            <pre class="command">{toolInstallCommand}</pre>
            <Copy text={toolInstallCommand} label="Copy the command" />
            <p class="small muted">
                Later, <code>{toolUpdateCommand}</code> gets the newest.
            </p>
        </div>
    );
}

/** The file to download: one for the system chosen, and the others to choose instead. */
function DownloadIt({ what, download, onChoose }: { what: string; download: WorkerDownload | null; onChoose: (download: WorkerDownload) => void }) {
    const others = ALL_DOWNLOADS.filter((other) => other !== download);
    return (
        <div class="download-peon">
            {download !== null && (
                <a class="button button-primary" href={downloadUrl(download)}>
                    Download {what} for {download.system}
                </a>
            )}
            <p class="small muted">
                {download === null ? "Pick the machine's system: " : "For another system: "}
                {others.map((other, index) => (
                    <span key={other.file}>
                        {index > 0 && " · "}
                        <button type="button" class="link-button" onClick={() => onChoose(other)}>
                            {other.system}
                        </button>
                    </span>
                ))}
            </p>
            {download !== null && <p class="small muted">One file, with nothing to install. Your browser may ask whether to keep it, since it isn't signed yet: keep it. The command below finds it in your Downloads folder.</p>}
        </div>
    );
}
