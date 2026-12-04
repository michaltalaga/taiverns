# tAIvern

One queue for every AI job of every project, run by thin workers on any machine with a GPU: a project posts a quest, and any free peon takes it and hands back the loot.

- **Private first:** the maintainer's own machines and projects.
- **Built so it can one day be public and open source:** an AI Horde for any AI task, with reputation and badges.
- **No use case is assumed:** each kind of job is a plugin and a client call.

**Status:** designed; nothing built yet. The design docs are committed; the repository has no remote yet.

## Read first

1. [CONTEXT.md](CONTEXT.md): the goals, the problems it solves, every decision with what was weighed and turned down, and what already exists (with sources). Read it whole before proposing anything.
2. [DESIGN.md](DESIGN.md): how it is built. It covers:
   - the parts;
   - a quest's life;
   - how a worker is chosen;
   - models and files by hash;
   - the worker and its plugins;
   - the API and the clients;
   - the repository's layout;
   - the plan and the open questions.
3. `CLAUDE.local.md`, if it exists. It is never committed and holds private notes for the maintainer's machine: where the code to reuse is, the machine, how the maintainer likes to work.

## Settled: don't reopen without the maintainer

- **No ComfyUI**, in any role.
- **Every scenario runs in the worker's process, through plugins built into the worker** (`IPlugin`): one approach for all, not a separate program per runtime. Crashes are handled by a watchdog, leases and the rule of two crashes.
- **The worker is thin:** it pulls quests, pulls model files by hash, runs, and reports.
- **Everyone connects out;** the server never calls a worker or a client.
- **The server knows nothing about AI,** and runs on Cloudflare: a Cloudflare Worker in TypeScript, one Durable Object for the board, R2 for files.
- **Private first.** From the first version, every quest is recorded well enough to replay it, and every quest giver and worker has a key.
- **The licence is MIT** (`LICENSE`), with the copyright held by "the tAIvern contributors".
- **The name and its casing:**
  - tAIvern, the brand;
  - `Taivern` in .NET;
  - `taivern` for npm, the command, the repository, the Cloudflare Worker and the Docker image `taivern/worker`.
- **The theme's words:** tavern, quest, quest giver, patron (a person), peon (the worker), loot, innkeeper, gold, XP. A model has no theme word.
- **Plain words underneath, the theme on the surface.** The theme is for what people see: the dashboard, the README, the logo, levels and badges. Code, the API, packages, commands and configuration use plain words (`Job`, `Worker`, `Account`, `/jobs`, `Taivern.Worker`). DESIGN.md, "Words", gives each pair.
- **"Cloudflare Worker" in full,** never a bare "Worker": in tAIvern, a worker is a peon.

What is still open is listed at the end of DESIGN.md. Settle those questions with the maintainer before building on them.

## This repository is public

Nothing private goes into a committed file:

- no paths on anyone's machine;
- no names of the maintainer's other projects;
- no keys, tokens or addresses of servers;
- no personal details;
- no statement of which models anyone runs.

Such things go in `CLAUDE.local.md`, which `.gitignore` keeps out. Examples in docs and code are generic (`my-image-model`). When you write about other projects, say how they fit tAIvern's needs, not how good they are.

## Conventions

The code conventions are in CONTEXT.md, "Conventions": long lines, identity by object reference, nullable rather than sentinel values, providers and typed extension points, and tests that assert on values they put in.

## Keep the docs honest

When a step of DESIGN.md's plan lands, or a decision changes, update DESIGN.md and CONTEXT.md in the same change. A changed decision gets its reason in CONTEXT.md's decision list, beside what it replaced. CONTEXT.md's "Status" says where things stand.

## Git

Commit only when the maintainer asks.
