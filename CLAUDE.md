# tAIverns: engineering rules

An LLM writes all the code in this repository. These rules apply to every change, however small, and to every session: cloud or local, a project thread or a plain session, a GitHub Action, and any sub-session or agent a session starts.

## Where these rules come from

This file, the Claude Code hooks, the lint and format settings and the GitHub workflows come from the Copier template `michaltalaga/project-template` (answers in `.copier-answers.yml`). A generic improvement belongs there, so every project gets it: change it in the template, then pull it in here with `node scripts/update-templates.ts`. The workflows here only call the template's shared workflows, so a change to those reaches this project at once.

Templates layered on top of this one (any other `.copier-answers.<name>.yml` in the root names one) add their own files, and their rules for Claude in `.claude/rules/`, which Claude Code loads like this file. Rules that only this project needs go there too, one file per topic.

`node scripts/update-templates.ts` pulls in the changes of every template this project is made from, project-template first, each in a commit of its own. It needs a clean working tree, and stops at a conflict: resolve it, commit, and run it again.

## Shared memory

When you learn something lasting (a decision, a preference of Michal's, a fact that cost effort to find), add it to `docs/memory.md` in one line, in the same commit as the work. Save memory nowhere else: not in Claude Code's auto memory (`~/.claude/projects/*/memory`) and not in a project's own memory, because only the repository is seen by every session. Don't record what the code, this file or the git history already says.

@docs/memory.md

## Clean code

Keep modules and functions small, each doing one job. Use names that say what a thing is and what it does. Don't duplicate logic or hide side effects. Give every tuning number a named constant.

Formatting is automatic: a Claude Code hook formats (dprint) and lint-fixes (oxlint) each file you edit in `./`, and a pre-commit hook does the same on commit. Don't fix spacing or indentation by hand; fix any lint error it reports, because CI fails on lint errors but never on formatting.

Lines have no length limit. The formatter keeps the line breaks you write and never adds one, so where a line breaks is your choice: break only where it shows structure (one item per line of a list, one step per line of a chain, one branch per line of a condition), never just to keep a line short.

Follow SOLID, especially dependency inversion (depend on interfaces, not concrete classes) and open/closed (add behaviour with new code, such as a new provider or hook, rather than by editing working code). Keep it simple (KISS): pick the plainest design that does the job. Don't build features nobody needs yet (YAGNI); this doesn't cover the provider model below, which is a deliberate choice.

## TypeScript only

Write all code in TypeScript: the app, its tests and configs, Claude Code hooks and CI scripts. No JavaScript files (`.js`, `.mjs`, `.cjs`). Node runs `.ts` files directly by stripping the types, so what Node runs as it is (hooks, scripts, configs, and an app with no build step) uses only erasable syntax (no enums, namespaces or parameter properties) and imports other files by their `.ts` name. Code that a build tool compiles (a bundler, a test runner that transforms it) may use all of TypeScript. `tsconfig.json` type-checks every `.ts` file in the project as part of `npm run check`; where part of the app is compiled by a build tool, a tsconfig of its own type-checks that part without `erasableSyntaxOnly`.

## Provider model: depend on abstractions

The project will grow in many directions, so the provider model is the default. Define every concept and every subsystem first as an interface. Each concrete implementation is a *provider* of that interface. All other code talks only to the interface.

Build every system open for extension and closed for modification, even when only one variant exists today. Content, configuration and business rules (including the engines that run them) are never hardcoded in core code: they come from providers, and engines expose hooks at the steps that others may want to change. A new variant or a new modifier is then added as new code plugged in, without editing the core.

Be pragmatic: don't wrap trivial helpers or pure utility functions in an interface unless there is a reason, such as a second implementation or a test that needs to replace it.

- Code that uses a provider never imports the concrete class. It receives the provider through its constructor or a factory parameter.
- Choose and wire providers in one place: the composition root at startup. Don't use global singletons, and don't scatter `new SomeConcreteProvider()` calls through the code.
- Swapping a provider (a new view, a new ruleset, a test double) must need changes only in the composition root.
- Dependencies point inward. The domain (models and rules) depends on nothing. Presentation and infrastructure depend on the domain's interfaces, never the other way round.

### What this means for each area

**Domain and rules.** Every model and every rule sits behind an interface. A ruleset is a provider, so rules can be changed, versioned or replaced without touching the code that calls them.

**Presentation.** Domain and rules code never touches the DOM, a rendering engine or any UI library. It talks to presentation interfaces, and each view is a provider of them. It must be possible to write a headless provider, so rules can run in tests and on the server without a screen.

**Infrastructure.** Storage, networking, time and randomness also sit behind interfaces, so tests and the server can replace them.

## Hooks: change a step without touching the rest

Providers keep parts swappable; hooks keep them independent. Where several parts may change one value or one step (a price, a list, a multi-step sequence), the shared code asks an ordered list of hooks or steps instead of knowing who takes part. Adding or removing a hook needs no change to the code that runs them.

## Tests

Nothing is done until it is tested. Every change is covered by tests in the same commit.

- **Unit tests** for rules, view models and providers. They run headless, with test doubles for randomness, storage and time.
- **End-to-end tests** (Playwright) for every user-facing flow, run against a production build, with any randomness fixed by a seed. Unit tests alone are never enough for anything the user sees.
- **Click through the interface.** E2E tests drive the UI the way a user does: click every button, fill every form, walk every screen of the flow, and check that each step works and shows the right result.
- **Check that it looks right.** For every screen you add or change, take screenshots and look at them yourself. Layout must be tidy: nothing overlapping, cut off, misaligned or unreadable. Keep screenshot comparisons in the E2E suite so visual breakage is caught later.
- **Test behaviour, not data.** Assert what happened, what didn't happen, and in what order: the state that changed, the action refused. Don't assert exact message strings or exception messages; asserting the error's type or the refusal's kind is fine. The exception is user-facing text that is itself the feature, checked in E2E tests. Fewer tests that each check real logic beat many that pin wording.
- When the code gets its first layers, add an architecture test that checks that dependencies point inward, and keep it passing.
- When you add the unit test config, set coverage thresholds in it, and never lower them.
- Run the full check (`npm run check`) before you call work finished. After changing a hook in `.claude/hooks/` or a script in `.github/scripts/`, also run `node --test ".claude/hooks/*.test.ts"` (and `".github/scripts/*.test.ts"` when there are any).
- CI runs `check`, or, where the app's `package.json` has scripts named `ci:<part>`, each part on a machine of its own, all at the same time. The parts must together cover everything `check` does: what you add to `check`, add to a part too.

## Documentation

Write as little as needed. The code is the source of truth for how things work, so documentation says only what the code can't: the intent, the high-level design and why a choice was made. Never restate the code (file lists, function signatures, step-by-step logic), so that a code change that keeps the intent needs no doc change.

## How we work

- **Answers.** Short and to the point. Elaborate only when asked. No speculation. Avoid AI jargon; Michal is technical but not an AI expert.
- **Cloud sessions** (each has its own copy of the repository): work directly on `main` and push to `main` when done, whatever the size of the task.
- **Cloud environment setup** lives in the repository: `scripts/cloud-environment-setup.sh` runs each piece in `scripts/cloud-environment-setup.d/`, and a new setup step is a new piece there. The environment's "Setup script" field holds only the line that runs every repository's: `for setup in */scripts/cloud-environment-setup.sh; do [ ! -f "$setup" ] || bash "$setup"; done`.
- **Local sessions, small change** (a few lines, docs, a single focused fix): commit directly on `main`.
- **Local sessions, larger change** (a feature, a refactor, several files): work on a branch in a new git worktree (`git worktree add ../taiverns-<topic> -b <topic>`), then merge it into `main`.
- **Merging.** When the work is done and agreed as ready, merge it straight into `main` and push. Don't open a pull request and don't ask what to merge.
- **Before merging.** Many sessions run in parallel. Pull and rebase on the latest `main`, then make sure the build and all tests (unit and E2E) pass.
- **Commits.** Keep them small, one step each, with a clear message saying what changed and why.
