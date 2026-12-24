#!/usr/bin/env bash
# The test entry point: testwalk over testwalk.kdl. `tman test` (and the ./test shim it installs)
# runs this supervised; the results of each tier show in testwalk's reports.
#
#   ./test                                   the epic tier: every .NET test project, Fuzz excluded
#   ./test tests/BifrostQL.Server.Test       one project; further args go on to `dotnet test`
#   ./test --tier js                         testwalk's own options; the tiers are in testwalk.kdl
set -euo pipefail
cd "$(dirname "$0")/.."

command -v testwalk >/dev/null || {
  echo "test: testwalk is not on PATH (dotnet tool install -g Testwalk); scripts/test-epic.sh runs the epic tier without it" >&2
  exit 5
}

# Build nodes that outlive the run would work outside the process tree that supervises it.
export MSBUILDDISABLENODEREUSE=1

case "${1:-}" in
  "") exec testwalk --tier epic ;;
  --*) exec testwalk "$@" ;;
  *) exec testwalk --tier epic --select "$@" ;;
esac
