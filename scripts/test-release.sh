#!/usr/bin/env bash
# Release-tier test run: the full pre-release gate. Restores the complete
# net9/net10/net11 target matrix (-p:ReleaseTests=true) and runs the Fuzz
# category (pinned seeds — deterministic), which the epic tier skips.
# CI runs this in the release-tests job that gates pack-publish; run it
# locally before cutting a release tag. This is the command of testwalk.kdl's `release` tier.
#
# The SQL Server/Postgres/MySQL integration suites run against
# docker-compose.test.yml, brought up here; BifrostQL.Integration.Test reads
# their connection strings from local-databases.runsettings.
#
# The UI host tests serve the desktop SPA from wwwroot (gitignored Vite output),
# so scripts/build-ui-spa.sh builds it first; it skips when nothing changed.
#
#   ./scripts/test-release.sh
set -euo pipefail
cd "$(dirname "$0")/.."

docker compose -f docker-compose.test.yml up -d --wait
./scripts/build-ui-spa.sh

# In a testwalk tier the TRX reports go where testwalk reads them; run by hand, none are written.
REPORTS=()
[ -z "${TESTWALK_TEST_REPORTS:-}" ] || REPORTS=(--logger trx --results-directory "$TESTWALK_TEST_REPORTS")

# TestTfmsInParallel=false runs a project's net9/net10/net11 testhosts one after another.
# In parallel, the three Integration testhosts peak near 12 GB together, more than a shared
# runner booking; one at a time peaks near 6 GB. The hang guard is in Directory.Build.props.
dotnet test BifrostQL.sln -p:ReleaseTests=true -p:TestTfmsInParallel=false "${REPORTS[@]}" "$@"
