// What someone who isn't signed in sees, at any address: what tAIverns is, the problems it solves, how it works and what
// it runs, as the README tells it, with the card that signs a user in at the top, and links to the repository.

import type { ComponentChildren } from "preact";
import { FeatureIcon, type FeatureIconName, GpuBrawl, QuestFlow, TavernScene } from "../components/landing-art";
import { ProviderIcon } from "../components/provider-icons";
import { REPOSITORY } from "../peon-links";
import { Logo, SignInCard } from "./sign-in";

/** The page scrolls to its parts by their ids, since the part of the address after # names the dashboard's pages (router.ts). */
function scrollTo(id: string) {
    document.getElementById(id)?.scrollIntoView({ behavior: "smooth", block: "start" });
}

function showSignIn() {
    const card = document.getElementById("sign-in");
    card?.scrollIntoView({ behavior: "smooth", block: "center" });
    card?.querySelector("input")?.focus({ preventScroll: true });
}

const problems = [
    {
        problem: "Projects fight over the GPU",
        answer: "Each project locks the GPU its own way, and the second one to start runs the first out of memory. With tAIverns, one peon owns each GPU and runs one quest at a time, with one model loaded; the rest wait their turn.",
    },
    {
        problem: "The same AI tooling, built in every project",
        answer: "Engines, model downloads, retries and progress are written once, in the peon. A project keeps what is its own, deciding what to make, and posts a quest where it used to run its engine.",
    },
    {
        problem: "Models bigger than the card",
        answer: "The peon keeps a model's weights in RAM or reads them from disk when the card is too small, and tries a pass that ran out of memory again.",
    },
    {
        problem: "GPUs behind other people's routers",
        answer: "Everyone connects out: projects and peons call the server, and it never calls them. A peon needs no open port, no tunnel and no VPN.",
    },
    {
        problem: "Every machine is different",
        answer: "Each peon picks the build of each engine that suits its GPU: CUDA for NVIDIA, Vulkan for AMD and Intel, Metal or Core ML on Apple silicon, the CPU where nothing is better.",
    },
    {
        problem: "Jobs that run for minutes",
        answer: "A quest reports its progress and can be cancelled. One whose peon goes quiet goes back to the queue; one that crashes a peon twice fails for good.",
    },
];

const features: readonly { icon: FeatureIconName; title: string; body: ComponentChildren }[] = [
    {
        icon: "code",
        title: "Post quests from .NET and Node",
        body: (
            <>
                <code>Taiverns.Client</code> and <code>@taiverns/client</code> post a quest, follow its progress and collect its loot in a few lines, from one connection string.
            </>
        ),
    },
    {
        icon: "agent",
        title: "Let coding agents use your GPU",
        body: (
            <>
                <code>taiverns mcp</code> lets an agent see the tAIvern's models, add one from Hugging Face, post quests and save the loot where it works.
            </>
        ),
    },
    {
        icon: "cloud",
        title: "Give cloud agents a GPU at home",
        body: "An agent in a cloud sandbox posts its quests through your tAIvern's store, and the peon at home only connects out.",
    },
    {
        icon: "terminal",
        title: "Script it from the command line",
        body: (
            <>
                The <code>taiverns</code> command posts quests, adds models and says what a peon lacks, with no code to write.
            </>
        ),
    },
    {
        icon: "machines",
        title: "Add GPUs wherever they are",
        body: "Another PC, a friend's machine or a rented GPU: one join link, one command, and the queue drains faster.",
    },
    {
        icon: "share",
        title: "Share a tAIvern",
        body: "Open one and own it. Peons and quest givers join with both sides' consent, and a tAIvern's work stays in it.",
    },
    {
        icon: "hash",
        title: "Models by hash",
        body: "Add a model from Hugging Face or your disk. Every file is named by its sha256, and downloaded once, only after someone says yes.",
    },
    {
        icon: "lock",
        title: "Keep your files to yourself",
        body: "The server keeps no files. Inputs and loot go peer to peer, or through a bucket, a OneDrive or a Google Drive folder you connect.",
    },
    {
        icon: "replay",
        title: "Replay any quest",
        body: "Every quest is recorded well enough to make it again: its peon, its model's files by hash, its plugin, seeds and settings.",
    },
];

const kinds = [
    { kind: "image.generate", what: "images from a prompt, with LoRAs and reference images" },
    { kind: "image.edit", what: "an image edited from a prompt, with more images as references" },
    { kind: "image.matte", what: "a matte of a picture's subject, to cut it out with" },
    { kind: "image.embed", what: "a picture's embedding, to search, group or compare pictures by" },
    { kind: "image.detect", what: "the objects in a picture: boxes, scores, classes and keypoints" },
    { kind: "mesh.generate", what: "a textured 3D mesh of one picture" },
];

const words = [
    { word: "a tAIvern", means: "a queue, with its models, its peons and its quest givers" },
    { word: "a quest", means: "a job: a kind, its input and its files" },
    { word: "a quest giver", means: "a project or an agent that posts quests, with a key" },
    { word: "a peon", means: "the program that runs quests on a machine with a GPU" },
    { word: "loot", means: "what a quest hands back" },
];

function GitHubLink({ label, className }: { label: string; className: string }) {
    return (
        <a class={className} href={REPOSITORY} target="_blank" rel="noreferrer">
            <ProviderIcon provider="github" />
            {label}
        </a>
    );
}

function Section({ id, title, lead, children }: { id: string; title: string; lead: string; children: ComponentChildren }) {
    return (
        <section id={id} class="landing-section" aria-labelledby={`${id}-title`}>
            <h2 id={`${id}-title`}>{title}</h2>
            <p class="landing-section-lead">{lead}</p>
            {children}
        </section>
    );
}

export function Landing({ refusal }: { refusal: string | null }) {
    return (
        <div class="landing">
            <header class="landing-bar">
                <Logo />
                <nav class="landing-nav" aria-label="tAIverns">
                    <button type="button" class="landing-nav-link landing-nav-link-wide" onClick={() => scrollTo("how-it-works")}>
                        How it works
                    </button>
                    <GitHubLink label="GitHub" className="landing-nav-link" />
                    <button type="button" class="button button-small button-primary" onClick={showSignIn}>
                        Sign in
                    </button>
                </nav>
            </header>
            <main>
                <section class="landing-hero">
                    <div class="landing-hero-text">
                        <p class="landing-eyebrow">Open source, MIT, on your own GPUs</p>
                        <h1>One queue for the AI work of all your projects</h1>
                        <p class="landing-lead">
                            Your apps, scripts and coding agents post <strong>quests</strong> to a <strong>tAIvern</strong>. A thin <strong>peon</strong> on each machine with a GPU takes them one at a time, fetches the model it needs, runs the quest and hands back the <strong>loot</strong>.
                        </p>
                        <div class="landing-actions">
                            <button type="button" class="button button-primary" onClick={() => scrollTo("how-it-works")}>
                                See how it works
                            </button>
                            <GitHubLink label="Source on GitHub" className="button" />
                        </div>
                    </div>
                    <div class="landing-hero-card">
                        <SignInCard refusal={refusal} />
                    </div>
                    <div class="landing-hero-art">
                        <TavernScene />
                    </div>
                </section>

                <Section id="how-it-works" title="How it works" lead="Projects post quests to a tAIvern; a free peon whose machine can run a quest claims it, runs it, and hands back its loot.">
                    <div class="landing-figure">
                        <QuestFlow />
                        <QuestFlow tall />
                    </div>
                    <div class="landing-grid landing-grid-4">
                        <div class="landing-point">
                            <h3>The server is a queue</h3>
                            <p>It knows nothing about AI. To it, a quest is a kind, some JSON and the hashes of its files. It runs on Cloudflare, and anyone can deploy their own.</p>
                        </div>
                        <div class="landing-point">
                            <h3>Everyone connects out</h3>
                            <p>Projects and peons call the server, and the server never calls them, so a GPU behind any router can join.</p>
                        </div>
                        <div class="landing-point">
                            <h3>The peon is thin</h3>
                            <p>It pulls a quest, pulls the model files it lacks, runs the quest through a plugin, and reports its progress and its loot.</p>
                        </div>
                        <div class="landing-point">
                            <h3>Files by hash</h3>
                            <p>Inputs, loot and model files are named by their sha256, so none is sent again to where it already is.</p>
                        </div>
                    </div>
                </Section>

                <Section id="problems" title="The problems it solves" lead="Each one was met in practice, by projects that run AI on the GPUs at hand, before tAIverns was thought of.">
                    <div class="landing-figure">
                        <GpuBrawl />
                    </div>
                    <div class="landing-grid">
                        {problems.map((item) => (
                            <div key={item.problem} class="landing-problem card">
                                <h3>{item.problem}</h3>
                                <p>{item.answer}</p>
                            </div>
                        ))}
                    </div>
                </Section>

                <Section id="features" title="What you can do with it" lead="No use case is assumed: each kind of quest is a plugin in the peon and a call from a client.">
                    <div class="landing-grid">
                        {features.map((feature) => (
                            <div key={feature.title} class="landing-feature">
                                <span class="landing-feature-icon">
                                    <FeatureIcon name={feature.icon} />
                                </span>
                                <div>
                                    <h3>{feature.title}</h3>
                                    <p>{feature.body}</p>
                                </div>
                            </div>
                        ))}
                    </div>
                </Section>

                <Section id="kinds" title="What it runs" lead="Each kind of quest is a plugin built into the peon and a JSON contract. A new kind needs a plugin and a contract, never a change to the server.">
                    <ul class="landing-kinds">
                        {kinds.map((item) => (
                            <li key={item.kind} class="card">
                                <code>{item.kind}</code>
                                <span>{item.what}</span>
                            </li>
                        ))}
                    </ul>
                    <p class="muted small">Chat with an LLM, speech and more 3D models are among the plugins planned. Which models run each kind is up to each tAIvern's owner.</p>
                </Section>

                <Section id="words" title="Tavern talk" lead="The theme is for what you see. Code, the API and commands use plain words: a pool, a job, a worker.">
                    <dl class="landing-words">
                        {words.map((item) => (
                            <div key={item.word}>
                                <dt>{item.word}</dt>
                                <dd>{item.means}</dd>
                            </div>
                        ))}
                    </dl>
                </Section>

                <Section id="start" title="Pull up a chair" lead="You need a user on a server, a tAIvern, a peon, a model and a key for your project.">
                    <ol class="landing-steps">
                        <li>
                            <h3>Sign in</h3>
                            <p>An admin of this server makes your user. Sign in with your email and password, or with Google, Microsoft or GitHub where the server offers them.</p>
                        </li>
                        <li>
                            <h3>Open a tAIvern and add a peon</h3>
                            <p>Make a join link, then download one file and run one command on the machine with the GPU. No port to open.</p>
                        </li>
                        <li>
                            <h3>Add a model, make a key, post quests</h3>
                            <p>
                                Paste a model's Hugging Face link, make a quest giver key, and set its connection string as your project's <code>TAIVERNS_URL</code>.
                            </p>
                        </li>
                    </ol>
                    <div class="landing-actions landing-actions-center">
                        <button type="button" class="button button-primary" onClick={showSignIn}>
                            Sign in
                        </button>
                        <GitHubLink label="tAIverns on GitHub" className="button" />
                        <a class="button" href={`${REPOSITORY}#running-your-own-server`} target="_blank" rel="noreferrer">
                            Run your own server
                        </a>
                    </div>
                </Section>
            </main>
        </div>
    );
}
