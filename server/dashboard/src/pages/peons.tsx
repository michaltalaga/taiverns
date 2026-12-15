// How a machine becomes a peon with a key of its own, and no key copied to it (CONTEXT.md, decision 38): a tAIvern's
// owner invites one with a join link, a user approves a peon's pairing code, and a join link opened in a browser says
// what to do with it.

import type { CreatedJoinLink, JoinLink, Pairing, Pool } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { Chip, Copy, Empty, ErrorNote, Fact, Facts, Loading, PageHeader, Section } from "../components/ui";
import { type PoolNames, reaches, useMe } from "../context";
import { ago } from "../format";
import { useAction, useLoad, useNow } from "../hooks";
import { ALL_DOCKER_GPUS, ALL_DOWNLOADS, DOCKER_GPUS, type DockerGpu, DOTNET_TOOLS, type DotnetTool, downloadFor, downloadUrl, IMAGE, imagePullCommand, isDotnetTool, isDownload, joinCommand, joinLink, joinLinkState, pairCommand, type PeonWay, terminalOf, toolInstallCommand, toolUpdateCommand, VOLUME, type WorkerDownload } from "../peon-links";
import { href } from "../router";
import { Logo } from "./sign-in";

/** A tAIvern's owner invites a peon: a join link for their own machine, or pairing for any machine. */
export function InvitePeon({ pool, names, now }: { pool: Pool; names: PoolNames; now: number }) {
    const links = useLoad(() => api.joinLinks(pool.id), [pool.id], 15_000);
    // A new link is shown once: the server keeps only its code's hash.
    const [made, setMade] = useState<CreatedJoinLink | null>(null);
    const make = useAction(async () => {
        setMade(await api.createJoinLink(pool.id));
        await links.refresh();
    });
    const revoke = useAction(async (link: JoinLink) => {
        await api.revokeJoinLink(pool.id, link.id);
        if (made?.id === link.id) setMade(null);
        await links.refresh();
    });
    const origin = window.location.origin;
    const [choice, choose] = usePeonChoice();
    const way = wayOf(choice);
    return (
        <Section title="Invite a peon" id="invite">
            <p class="muted small section-note">A peon is a machine with a GPU that takes this tAIvern's quests. It gets a key of its own, so that no key is copied to it.</p>
            <h3 class="invite-step">1. Get the peon, on that machine</h3>
            <GetPeon choice={choice} onChoose={choose} />
            <h3 class="invite-step">2. Start it, in one of two ways</h3>
            <div class="invite-ways">
                <div class="card invite-way">
                    <h3>A join link, for your own machine</h3>
                    <p class="small">
                        The machine trades it for a peon key of its own, in {names.account(pool.ownerAccountId)}'s account, and serves {pool.name}. A link works once, within an hour.
                    </p>
                    {made === null
                        ? (
                            <div class="toolbar">
                                <button type="button" class="button button-primary" disabled={make.busy} onClick={() => void make.run()}>
                                    Make a join link
                                </button>
                            </div>
                        )
                        : <MadeLink made={made} way={way} onDone={() => setMade(null)} />}
                    <ErrorNote error={make.error} />
                </div>
                <div class="card invite-way">
                    <h3>Pairing, for any machine</h3>
                    <p class="small">
                        Open {terminalOf(way)} on the machine and run this. It shows a code: enter it on <a href={href({ page: "pair" })}>Pair a peon</a>, signed in as the peon's owner, and pick the tAIverns it serves.
                    </p>
                    <pre class="command">{pairCommand(origin, way)}</pre>
                    <Copy text={pairCommand(origin, way)} label="Copy the command" />
                </div>
            </div>
            <ErrorNote error={links.error} />
            {(links.data ?? []).length > 0 && (
                <div class="list">
                    {links.data!.map((link) => <JoinLinkRow key={link.id} link={link} names={names} now={now} busy={revoke.busy} onRevoke={() => void revoke.run(link)} />)}
                </div>
            )}
            <ErrorNote error={revoke.error} />
            <p class="muted small">
                For scripts, where nobody is at the machine, a peon still starts with a peon key from <a href={href({ page: "keys" })}>your keys</a>, which serves the tAIverns picked when it is made and those it is added to here: <code>taiverns worker --server {origin} --key &lt;the peon key&gt;</code>.
            </p>
        </Section>
    );
}

function MadeLink({ made, way, onDone }: { made: CreatedJoinLink; way: PeonWay | null; onDone: () => void }) {
    const command = joinCommand(joinLink(window.location.origin, made.code), way);
    return (
        <div class="callout callout-good" role="status">
            <p class="small">Open {terminalOf(way)} on the machine and run this. Copy it now: the link is shown only this once.</p>
            <pre class="command">{command}</pre>
            <div class="form-actions">
                <Copy text={command} label="Copy the command" />
                <button type="button" class="button" onClick={onDone}>
                    Done
                </button>
            </div>
        </div>
    );
}

function JoinLinkRow({ link, names, now, busy, onRevoke }: { link: JoinLink; names: PoolNames; now: number; busy: boolean; onRevoke: () => void }) {
    const state = joinLinkState(link, now);
    return (
        <div class="row">
            <div class="row-main">
                <div class="row-title">
                    {state === "used" ? link.machine : "A join link"}
                    {state === "unused" && <Chip tone="waiting">Unused</Chip>}
                    {state === "used" && <Chip tone="good">Joined</Chip>}
                    {state === "expired" && <Chip tone="quiet">Expired</Chip>}
                </div>
                <div class="row-meta">
                    {state === "used" && (
                        <>
                            joined {ago(link.usedAt!, now)}, as a peon of {names.account(link.accountId)}'s · its key is on their keys page
                        </>
                    )}
                    {state === "unused" && <>made {ago(link.createdAt, now)} · expires {ago(link.expiresAt, now)}</>}
                    {state === "expired" && <>made {ago(link.createdAt, now)} · expired unused</>}
                </div>
            </div>
            {state === "unused" && (
                <button type="button" class="button button-small button-danger" disabled={busy} onClick={onRevoke}>
                    Revoke
                </button>
            )}
        </div>
    );
}

/** A user approves a peon that shows a pairing code: its key goes into their account, for the tAIverns they pick. */
export function PairPage() {
    const me = useMe();
    const now = useNow();
    const pools = useLoad(() => api.pools(), [me.pools.join(",")]);
    const theirs = (pools.data ?? []).filter((pool) => me.role === "account" && reaches(me, pool.id));
    const [code, setCode] = useState("");
    const [found, setFound] = useState<{ code: string; pairing: Pairing } | null>(null);
    const [picked, setPicked] = useState<string[]>([]);
    const [approved, setApproved] = useState<Pairing | null>(null);
    const find = useAction(async () => {
        const pairing = await api.findPairing(code);
        setFound({ code, pairing });
        setPicked(theirs.length === 1 ? [theirs[0]!.id] : []);
        setApproved(null);
    });
    const approve = useAction(async (pairing: { code: string }) => {
        setApproved(await api.approvePairing(pairing.code, picked));
        setFound(null);
        setCode("");
    });
    const header = (
        <PageHeader title="Pair a peon">
            <p class="lead">
                A peon started with <code>{pairCommand(window.location.origin)}</code>, and no key, shows a code. Enter it here to give that machine a peon key of its own, in your account.
            </p>
        </PageHeader>
    );
    if (me.role !== "account") {
        return (
            <main class="page">
                {header}
                <Empty title="Only a user approves a peon.">
                    <p>Its key goes into the account of whoever approves it: sign in with your account key.</p>
                </Empty>
            </main>
        );
    }
    const poolName = (id: string) => (pools.data ?? []).find((pool) => pool.id === id)?.name ?? id;
    return (
        <main class="page">
            {header}
            {approved !== null && (
                <div class="card callout callout-good" role="status">
                    <h2>{approved.machine} is your peon</h2>
                    <p>
                        It gets its key the next time it asks, within seconds, and serves {(approved.pools ?? []).map(poolName).join(", ")}. Its key is on <a href={href({ page: "keys" })}>your keys</a>, where you can revoke it.
                    </p>
                    {approved.pools?.[0] !== undefined && <a href={href({ page: "pool", poolId: approved.pools[0], tab: "workers" })}>See it among {poolName(approved.pools[0])}'s peons ›</a>}
                </div>
            )}
            {found === null
                ? (
                    <form
                        class="card form"
                        onSubmit={(event) => {
                            event.preventDefault();
                            void find.run();
                        }}
                    >
                        <label for="pairing-code">The code the peon shows</label>
                        <div class="input-row">
                            <input id="pairing-code" class="code-input" value={code} placeholder="ABCD-EFGH" autoComplete="off" autoCapitalize="characters" spellcheck={false} onInput={(event) => setCode((event.target as HTMLInputElement).value)} />
                            <button type="submit" class="button button-primary" disabled={find.busy || code.trim() === ""}>
                                Find the peon
                            </button>
                        </div>
                        <ErrorNote error={find.error} />
                    </form>
                )
                : (
                    <div class="card callout callout-warning pairing">
                        <h2>Approve {found.pairing.machine}?</h2>
                        <Facts>
                            <Fact label="Machine">{found.pairing.machine}</Fact>
                            <Fact label="Connects from">{found.pairing.from ?? "Unknown"}</Fact>
                            <Fact label="Code expires">{ago(found.pairing.expiresAt, now)}</Fact>
                        </Facts>
                        <p>
                            <strong>Approve only a peon you started yourself, just now.</strong> Approving gives this machine a peon key in your account: it takes the quests of the tAIverns you pick, and sees what they hold. If someone sent you this code, don't approve it.
                        </p>
                        {pools.data === null ? <Loading /> : theirs.length === 0
                            ? (
                                <p>
                                    You belong to no tAIvern yet, so there is nothing for it to serve: <a href="#/">open one</a> first.
                                </p>
                            )
                            : (
                                <fieldset class="choices">
                                    <legend>The tAIverns it serves</legend>
                                    {theirs.map((pool) => (
                                        <label key={pool.id} class="check">
                                            <input type="checkbox" checked={picked.includes(pool.id)} onChange={(event) => setPicked((event.target as HTMLInputElement).checked ? [...picked, pool.id] : picked.filter((id) => id !== pool.id))} />
                                            <span>
                                                {pool.name}
                                                {pool.ownerAccountId !== me.account.id && <span class="muted small"> · you are a member</span>}
                                            </span>
                                        </label>
                                    ))}
                                    <p class="muted small">Add it to others, or remove it, later on each tAIvern's Peons tab: it follows without being started again.</p>
                                </fieldset>
                            )}
                        <ErrorNote error={approve.error} />
                        <div class="form-actions">
                            <button type="button" class="button button-primary" disabled={approve.busy || picked.length === 0} onClick={() => void approve.run(found)}>
                                Approve
                            </button>
                            <button
                                type="button"
                                class="button"
                                onClick={() => {
                                    setFound(null);
                                    approve.clear();
                                }}
                            >
                                Not this one
                            </button>
                        </div>
                    </div>
                )}
        </main>
    );
}

/**
 * A join link opened in a browser, signed in or not. The code stays in the address after the #, which the browser never
 * sends: opening the link used nothing up, and the page only says what to run on the machine.
 */
export function JoinLinkPage({ code }: { code: string }) {
    const [choice, choose] = usePeonChoice();
    const way = wayOf(choice);
    const command = joinCommand(joinLink(window.location.origin, code), way);
    return (
        <main class="sign-in">
            <div class="sign-in-card card join-card">
                <Logo large />
                <h1>A join link for a peon</h1>
                <p>It makes a machine with a GPU a peon of a tAIvern. On that machine, first get the peon:</p>
                <GetPeon choice={choice} onChoose={choose} />
                <p>Then open {terminalOf(way)} and run this:</p>
                <pre class="command">{command}</pre>
                <Copy text={command} label="Copy the command" />
                <p class="muted small">It works once, within an hour of being made. Opening it here used nothing up.</p>
                <p class="small">
                    <a href="#/">Open the dashboard</a>
                </p>
            </div>
        </main>
    );
}

/** One of the ways to get the peon, as a tab: which way it comes to, given what was chosen within each. */
interface WayTab {
    readonly label: string;
    readonly way: (choice: PeonChoice) => PeonWay | null;
}

const DOWNLOAD_TAB: WayTab = { label: "Download it", way: (choice) => choice.download };
const DOCKER_TAB: WayTab = { label: "Run it with Docker", way: (choice) => choice.gpu };
const TABS: readonly WayTab[] = [DOWNLOAD_TAB, { label: "Install it with .NET", way: () => DOTNET_TOOLS.install }, { label: "Run it with .NET", way: () => DOTNET_TOOLS.run }, DOCKER_TAB];

/**
 * How the machine that becomes the peon gets it: the tab picked, and what was chosen within the tabs that choose. The
 * download is for the browser's own system to start with, and the image for an NVIDIA GPU; each is kept while another
 * tab is picked, so that going back to it finds it again.
 */
interface PeonChoice {
    readonly tab: WayTab;
    readonly download: WorkerDownload | null;
    readonly gpu: DockerGpu;
}

function usePeonChoice(): [PeonChoice, (choice: PeonChoice) => void] {
    return useState<PeonChoice>(() => ({ tab: DOWNLOAD_TAB, download: downloadFor((navigator as Navigator & { userAgentData?: { platform?: string } }).userAgentData?.platform, navigator.userAgent), gpu: DOCKER_GPUS.nvidia }));
}

function wayOf(choice: PeonChoice): PeonWay | null {
    return choice.tab.way(choice);
}

/** Every way to get the peon, side by side: the download for the machine's system, the .NET tool, installed or run by dnx, or the Docker image. */
function GetPeon({ choice, onChoose }: { choice: PeonChoice; onChoose: (choice: PeonChoice) => void }) {
    const way = wayOf(choice);
    return (
        <div class="get-peon">
            <div class="filters" role="group" aria-label="How to get the peon">
                {TABS.map((tab) => (
                    <button key={tab.label} type="button" class={tab === choice.tab ? "filter filter-current" : "filter"} aria-pressed={tab === choice.tab} onClick={() => onChoose({ ...choice, tab })}>
                        {tab.label}
                    </button>
                ))}
            </div>
            {way === null || isDownload(way) ? <DownloadPeon download={way} onChoose={(download) => onChoose({ ...choice, download })} /> : isDotnetTool(way) ? <DotnetPeon tool={way} /> : <DockerPeon gpu={way} onChoose={(gpu) => onChoose({ ...choice, gpu })} />}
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
function DotnetPeon({ tool }: { tool: DotnetTool }) {
    if (!tool.installed) {
        return (
            <div class="download-peon">
                <p class="small">
                    For a machine with the .NET SDK 10 or newer, and nothing to install: <code>dnx</code> fetches the peon from NuGet the first time, once you say yes, and runs it. The command below starts with it, and so does starting the peon again later.
                </p>
            </div>
        );
    }
    return (
        <div class="download-peon">
            <p class="small">
                For a machine with the .NET SDK 10 or newer. Open a terminal there and install the peon, as the command <code>taiverns</code>:
            </p>
            <pre class="command">{toolInstallCommand}</pre>
            <Copy text={toolInstallCommand} label="Copy the command" />
            <p class="small muted">
                Later, <code>{toolUpdateCommand}</code> gets the newest.
            </p>
        </div>
    );
}

/** The peon to download: one file for the system chosen, and the others to choose instead. */
function DownloadPeon({ download, onChoose }: { download: WorkerDownload | null; onChoose: (download: WorkerDownload) => void }) {
    const others = ALL_DOWNLOADS.filter((other) => other !== download);
    return (
        <div class="download-peon">
            {download !== null && (
                <a class="button button-primary" href={downloadUrl(download)}>
                    Download the peon for {download.system}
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
