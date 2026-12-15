# tAIverns

One queue for every AI job of every project, run by thin workers on any machine with a GPU: a project posts a quest, and any free peon takes it and hands back the loot.

- **Many tAIverns:** the server hosts many tAIverns, each with its own queue. A user opens one and owns it; peons and quest givers join it, with both sides' consent.
- **Private first:** the maintainer's own machines and projects, in a private tAIvern.
- **Built so it can one day be public and open source:** an AI Horde for any AI task, with reputation and badges.
- **No use case is assumed:** each kind of job is a plugin and a client call.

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
- **The server knows nothing about AI,** and runs on Cloudflare: a Cloudflare Worker in TypeScript, a Durable Object for each tAIvern's board and one for the directory, and each tAIvern's files in a store its owner connects: a bucket, R2's or another S3-compatible store's, or a folder in their OneDrive or Google Drive (decisions 36 and 62).
- **A tAIvern's work stays in it:** only the peons that have joined a tAIvern take its quests, and only those in it see its quests, files and loot.
- **Private first.** From the first version, every quest is recorded well enough to replay it, and every quest giver and worker has a key.
- **The licence is MIT** (`LICENSE`), with the copyright held by "the tAIverns contributors".
- **The name and its casing:**
  - tAIverns, the brand; a tAIvern, one group;
  - `Taiverns` in .NET;
  - `taiverns` for npm, the command, the repository, the Cloudflare Worker and the Docker image `taiverns/worker`.
- **The theme's words:** tAIvern (a user's queue, which peons and quest givers join), quest, quest giver, peon (the worker), loot, innkeeper, gold, XP. A person is a user, and the user who opens a tAIvern its owner: plain words, on the surface too. A model has no theme word, and neither has the server.
- **Plain words underneath, the theme on the surface.** The theme is for what people see: the dashboard, the README, the logo, levels and badges. Code, the API, packages, commands and configuration use plain words (`Job`, `Worker`, `Account`, `Pool`, `/jobs`, `Taiverns.Worker`). DESIGN.md, "Words", gives each pair.
- **"Cloudflare Worker" in full,** never a bare "Worker": in tAIverns, a worker is a peon.

What is still open is listed at the end of DESIGN.md. Settle those questions with the maintainer before building on them.

## This repository is public

Nothing private goes into a committed file:

- no paths on anyone's machine;
- no names of the maintainer's other projects;
- no keys, tokens or addresses of servers;
- no personal details;
- no statement of which models anyone runs.

Such things go in `CLAUDE.local.md`, which `.gitignore` keeps out. Examples in docs and code are generic (`my-image-model`). When you write about other projects, say how they fit tAIverns' needs, not how good they are.

## Conventions

The code conventions are in CONTEXT.md, "Conventions": long lines, identity by object reference, nullable rather than sentinel values, providers and typed extension points, and tests that test logic, not data: they check that what should happen happens, and never hard-code a string the code produces.

## Keep the docs honest

The docs hold the why and the design, not progress. What is built is what the code holds: check the code, and `git log`, before starting work.

- When a decision or the design changes, update DESIGN.md and CONTEXT.md in the same change. A changed decision gets its reason in CONTEXT.md's decision list, beside what it replaced.
- Don't record in the docs that something was built, or when (CONTEXT.md, decision 24).

## Git

How work reaches `main` is the template's (`CLAUDE.md`, "How we work"): in a cloud session, on `main`, pushed when it is done; locally, a small change on `main` and a larger one in a worktree of its own, merged into `main`; never through a pull request. A push to `main` goes live and releases once CI passes (CONTEXT.md, decision 40), so push only work whose checks passed.

- **Stop and ask the maintainer only when something really needs them:**
  - a check that fails, or can't be run;
  - a conflict with `main` that takes judgement;
  - a question the docs leave open, or a settled decision to reopen;
  - anything hard to undo.

## Where the template's rules give way

`CLAUDE.md` holds the rules all of the maintainer's projects share, from the template this repository is made from (CONTEXT.md, decision 72); this file holds its own. Where they differ, this file wins:

- **Languages:** the worker and the .NET clients are C#; "TypeScript only" covers the Node side. CI's scripts in `scripts/ci/` are still JavaScript; a new script is TypeScript.
- **The full check** is `npm test` at the top, not `npm run check`, and `dotnet test` for .NET (DESIGN.md, "The repository"). There is no `tsconfig.json` at the top: each workspace type-checks with its own.
- **Formatting** covers JavaScript and TypeScript alone, as decision 63 settles; Markdown, YAML and JSON stay as they are written.
- **Shared memory:** `docs/memory.md` is public, like everything committed, so what "This repository is public" keeps out goes in `CLAUDE.local.md`.

## Releasing

Every change that reaches `live` is released by CI, npm and .NET apart, with nothing done by hand (DESIGN.md, "CI").

- **A change that breaks the users** of `@taiverns/client`, or of the .NET packages and the worker, raises the two numbers in that side's `version.txt` in the same commit: `clients/npm/version.txt` or `clients/dotnet/version.txt`, `0.1` to `0.2` before 1.0, `1.4` to `2.0` after.
- **No tag `npm-v…` or `dotnet-v…` by hand:** the release makes them, and counts the next version from them.
