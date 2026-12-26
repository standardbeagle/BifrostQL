#!/usr/bin/env bash
# Checks models/week-approval.kdl and its variants, then drives BifrostQL through every scenario of it.
# Needs statewalk 1.5.0 or later (dotnet tool install -g Statewalk).
set -euo pipefail
cd "$(dirname "$0")"
model=models/week-approval.kdl
driver="dotnet WeekApproval.Driver/bin/Release/net10.0/WeekApproval.Driver.dll"
out=WeekApproval.Driver/obj/scenarios

dotnet build WeekApproval.Driver -c Release -v q --nologo
statewalk check "$model" --variants --out "$out/check"
statewalk gen "$model" --out "$out/gen"
statewalk run "$model" "$out/gen" models/week-approval.feature --driver "$driver" --refusals --jobs 4
statewalk run "$model" --variants --driver "$driver"
