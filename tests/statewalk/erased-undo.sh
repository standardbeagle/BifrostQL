#!/usr/bin/env bash
# Checks models/erased-undo.kdl and its variants, then drives BifrostQL through every scenario of it: on SQLite, and on PostgreSQL
# where ERASED_POSTGRES names a server ("Host=localhost;Port=5432;Username=postgres;Password=...").
set -euo pipefail
cd "$(dirname "$0")/../.."
model=tests/statewalk/models/erased-undo
out=tests/statewalk/ErasedUndo.Driver/obj/scenarios

dotnet build tests/statewalk/ErasedUndo.Driver -c Release -v q --nologo
statewalk check "$model.kdl" --variants --out "$out/check"
statewalk gen "$model.kdl" --out "$out/gen"
for on in memory ${ERASED_POSTGRES:+server}; do
    statewalk run "$model.kdl" "$out/gen" "$model.feature" --binders "$model.binders.kdl" --binder "$on" --refusals --jobs 4
    statewalk run "$model.kdl" --variants --binders "$model.binders.kdl" --binder "$on"
done
