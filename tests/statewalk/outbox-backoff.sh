#!/usr/bin/env bash
# Checks models/outbox-backoff.kdl and its variants, and drives the CDC outbox dispatcher through every scenario, on SQLite.
set -euo pipefail
cd "$(dirname "$0")/../.."
model=tests/statewalk/models/outbox-backoff
out=tests/statewalk/OutboxBackoff.Driver/obj/scenarios

dotnet build tests/statewalk/OutboxBackoff.Driver -c Release -v q --nologo
statewalk check "$model.kdl" --variants --out "$out/check"
statewalk gen "$model.kdl" --out "$out/gen"
statewalk run "$model.kdl" "$out/gen" "$model.feature" --binders "$model.binders.kdl" --binder product --refusals --jobs 4
statewalk run "$model.kdl" --variants --binders "$model.binders.kdl" --binder product
