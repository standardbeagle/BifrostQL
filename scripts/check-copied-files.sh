#!/usr/bin/env bash
# Files committed in two places on purpose must stay byte-identical. Each pair
# is "<source of truth> <copy>". A copy that drifts ships old behaviour from
# the place that holds it, and nothing else notices: examples/forms-sample
# served a two-commit-old bifrost-forms.css/.js (no autocomplete styles, no
# per-field validation messages) after the server's copy moved on.
#
# To change a copied file, edit the source and run this with --fix.
set -euo pipefail
cd "$(dirname "$0")/.."

PAIRS=(
  "src/BifrostQL.Server/wwwroot/bifrost-forms.css examples/forms-sample/wwwroot/bifrost-forms.css"
  "src/BifrostQL.Server/wwwroot/bifrost-forms-enhance.js examples/forms-sample/wwwroot/bifrost-forms-enhance.js"
)

fail=0
for pair in "${PAIRS[@]}"; do
  read -r src copy <<<"$pair"
  if ! cmp -s "$src" "$copy"; then
    if [[ "${1:-}" == "--fix" ]]; then
      cp "$src" "$copy"
      echo "check-copied-files: refreshed $copy from $src"
    else
      echo "check-copied-files: $copy differs from its source $src (run scripts/check-copied-files.sh --fix)" >&2
      fail=1
    fi
  fi
done
[[ $fail == 0 ]] || exit 1
echo "check-copied-files: ${#PAIRS[@]} copies match their sources"
