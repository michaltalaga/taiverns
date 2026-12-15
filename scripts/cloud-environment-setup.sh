#!/usr/bin/env bash
# Sets up a Claude Code cloud session's machine for this project, before Claude starts. It runs each piece in
# scripts/cloud-environment-setup.d/ in the order of their names, from the repository's root: each template layer,
# and the project, adds a piece there rather than editing this file. A piece that fails is reported and the rest
# still run, because a failed setup stops the session from starting. The cloud environment's "Setup script"
# field calls it (CLAUDE.md, "How we work"). Bash, not TypeScript: it runs before the project's Node is in place.
set -uo pipefail
cd "$(dirname "$0")/.." || exit 0
for piece in scripts/cloud-environment-setup.d/*.sh; do
  [ -f "$piece" ] || continue
  echo "== $piece"
  bash "$piece" || echo "!! $piece failed; the setup goes on."
done
exit 0
