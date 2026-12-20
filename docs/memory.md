# Shared memory

Lasting decisions, Michal's preferences and hard-won facts, one line each. Every session loads this file through `CLAUDE.md`. Don't repeat what the code, `CLAUDE.md` or the git history already says.

## Decisions

- Claude runs in GitHub Actions only to fix failing Dependabot PRs, to fix CI that fails on `main` (once per broken commit, pushing its fix to `main` like any session), and for the weekly docs cleanup; never on anyone else's PR: those runs hold secrets and a write token.
- Docs cleanup reaches `main` through a pull request that Michal reviews, because it deletes text. All other work merges straight into `main`.

## Preferences

- Node: always the latest release, pinned in `.nvmrc`.
- "The panel" can mean the peon's own page (its Now, Quests and Setup tabs), not only the dashboard: check which before changing either.

## Learned

- The Claude Actions secret `CLAUDE_CODE_OAUTH_TOKEN` comes from `claude setup-token` on Michal's account.
- E2E in a Claude cloud session: Playwright's own browser isn't installed. Run it with a temporary config whose `launchOptions.executablePath` is `/opt/pw-browsers/chromium_headless_shell-*/chrome-headless-shell-linux64/chrome-headless-shell`; the full `/opt/pw-browsers/chromium` fails every test on a favicon 404.
- Dashboard screenshots in a Claude cloud session: `system-ui` there is Inter, on CI DejaVu Sans, so baselines come out a few pixels off. Run Playwright with `FONTCONFIG_FILE` pointing at a config that includes `/etc/fonts/fonts.conf` and `<rejectfont>`s the `Inter` and `Inter Display` families: CI's baselines then pass, and new ones match CI's.
- The dashboard's `@playwright/test` is pinned to 1.63.0 because its Chromium (build 1243) is the one cloud sessions have in `/opt/pw-browsers`, and `cdn.playwright.dev` is blocked there: `npm run e2e -w @taiverns/dashboard` then runs in a session as it is, and the screenshots it keeps match CI's. A newer Playwright may need its screenshots taken anew.
- .NET in a Claude cloud session: `dotnet-install.sh --channel` fails, since `ci.dot.net` and `aka.ms` are blocked there. Give it `--version` (the `latest-sdk` of `https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json`) and `--azure-feed https://builds.dotnet.microsoft.com/dotnet`. Where `builds.dotnet.microsoft.com` is blocked too, Ubuntu's own `dotnet-sdk-10.0` from apt works (checked 2026-12-19).
- Lint is oxlint, not ESLint: typescript-eslint doesn't support TypeScript 7 (checked 2026-12). oxlint's type-aware rules run on tsgolint, which does.
- A Durable Object's SQLite counts as read every row a query visits, index entries too, so a `count(*)` reads every row it counts; a test sees a query's cost in its cursor's `rowsRead` (`server/api/test/reads.test.ts`).
- In a Claude cloud session `MachineTests.The_system_probe_finds_some_ram_free_and_no_more_than_the_machine_has` fails on a clean `main`: the container reports more RAM free than its 10 GB total (2026-12-19). The ContractTests' npm client tests need `npm run build -w @taiverns/client` first.
