# Installs the app's npm packages, as its lockfile pins them.
set -euo pipefail
cd .
npm ci --no-audit --no-fund
