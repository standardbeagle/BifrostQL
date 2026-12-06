#!/usr/bin/env bash
# The workspace has one lockfile, the root pnpm-lock.yaml (AGENTS.md "Package
# manager"). A nested pnpm-lock.yaml, a package-lock.json or a yarn.lock is
# read by nothing in CI (pnpm install --frozen-lockfile uses the root one), so
# it drifts silently and misleads whoever runs npm or yarn in that folder.
set -euo pipefail
cd "$(dirname "$0")/.."

stray=$(git ls-files -- '*pnpm-lock.yaml' '*package-lock.json' '*npm-shrinkwrap.json' '*yarn.lock' '*bun.lockb' '*bun.lock' \
  | grep -vx 'pnpm-lock.yaml' || true)
if [[ -n "$stray" ]]; then
  echo "check-lockfiles: only the root pnpm-lock.yaml may be committed; remove:" >&2
  echo "$stray" >&2
  exit 1
fi
echo "check-lockfiles: one lockfile (pnpm-lock.yaml)"
