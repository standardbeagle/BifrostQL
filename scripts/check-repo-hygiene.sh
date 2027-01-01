#!/usr/bin/env bash
# Runs the repo-hygiene checks the Repo Hygiene workflow runs, locally.
#
#   scripts/check-repo-hygiene.sh          static checks (seconds, no install)
#   scripts/check-repo-hygiene.sh --full   plus: build every workspace package,
#                                          prettier + eslint everywhere, and a
#                                          clean tree afterwards (no drifted
#                                          committed build output)
#
# Static checks:
#   - every written-down pnpm command builds its workspace deps first
#   - no commit since main flips a file's line endings
#   - one lockfile: the root pnpm-lock.yaml
#   - files committed in two places are identical
#   - no Playwright suite runs as a package's `test` (the pnpm -r test fan-out)
#   - changelog entries added side by side merge without a conflict
#   - every npm dependency a package lists is used
set -euo pipefail
cd "$(dirname "$0")/.."

node scripts/check-workspace-build-order.mjs
node scripts/check-line-endings.mjs
scripts/check-lockfiles.sh
scripts/check-copied-files.sh
node scripts/check-e2e-out-of-fanout.mjs
scripts/check-changelog-merge.sh
node scripts/check-unused-npm-deps.mjs --self-test
node scripts/check-unused-npm-deps.mjs

if [[ "${1:-}" == "--full" ]]; then
  pnpm install --frozen-lockfile --prefer-offline
  pnpm -r --if-present --sort build
  pnpm -r --if-present --no-bail format
  pnpm -r --if-present --no-bail lint
  # A build that rewrites a tracked file (committed output such as
  # samples/HostedSpa/wwwroot) or leaves an unignored one means the committed
  # copy had drifted from its sources.
  if [[ -n "$(git status --porcelain)" ]]; then
    echo "check-repo-hygiene: the build changed the tree; commit the regenerated output or gitignore it:" >&2
    git status --short >&2
    exit 1
  fi
  echo "check-repo-hygiene: build left the tree clean"
fi
