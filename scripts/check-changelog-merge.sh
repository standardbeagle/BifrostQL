#!/usr/bin/env bash
# Two changes that each add a changelog entry at the same place must merge
# without a person: .gitattributes marks both changelogs merge=union. This
# merges such branches in a throwaway repository that has the real
# .gitattributes, in both orders, and compares the whole file with what a
# person would write: each entry whole, once, unmixed, under its heading.
#
# What union does not do: when two new entries begin or end with the same line,
# that line is kept once, and two edits of one existing entry are both kept.
set -euo pipefail
cd "$(dirname "$0")/.."
root=$PWD
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# Only the repository's own attributes count, not this machine's git settings.
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
export GIT_AUTHOR_NAME=check GIT_AUTHOR_EMAIL=check@example.com
export GIT_COMMITTER_NAME=check GIT_COMMITTER_EMAIL=check@example.com

one=$'- **The first change.** It takes two lines\n  to say.\n\n  A second paragraph of the first.\n'
two=$'- **The second change.** It also takes\n  two lines.\n\n  A second paragraph of the second.\n'

# page <text under "### Changed"> <text between the two sections>
page() {
  printf '# Changelog\n\n## Unreleased\n\n### Changed\n\n%s- An older change.\n\n%s## 0.1.0\n\n### Fixed\n\n- A released fix.\n' "$1" "$2"
}

fail=0
# check <name> <file> <base> <one branch> <other branch> <merged> <merged, the other way round>
check() {
  local name=$1 file=$2 repo first second
  repo=$(mktemp -d "$work/XXXXXX")
  git -C "$repo" init -q -b main
  mkdir -p "$repo/$(dirname "$file")"
  cp "$root/.gitattributes" "$repo/"
  commit() { # <branch> <text>
    printf '%s' "$2" >"$repo/$file"
    git -C "$repo" add -A
    git -C "$repo" commit -qm "docs(changelog): $1"
  }
  commit main "$3"
  git -C "$repo" checkout -q -b one main && commit one "$4"
  git -C "$repo" checkout -q -b two main && commit two "$5"
  for order in "one two" "two one"; do
    read -r first second <<<"$order"
    git -C "$repo" checkout -q --detach "$first"
    if ! git -C "$repo" merge -q --no-edit "$second" >/dev/null 2>&1; then
      echo "check-changelog-merge: $file: $name: $second conflicts with $first" >&2
      git -C "$repo" merge --abort
      fail=1
    elif ! cmp -s "$repo/$file" <(printf '%s' "$6") && ! cmp -s "$repo/$file" <(printf '%s' "$7"); then
      echo "check-changelog-merge: $file: $name: $second merged into $first gives" >&2
      sed 's/^/    /' "$repo/$file" >&2
      fail=1
    fi
  done
}

nl=$'\n'
# $(...) drops the last newline, so the texts are compared without it.
for file in CHANGELOG.md site/src/content/docs/reference/changelog.md; do
  base=$(page "" "")
  check "two entries under one heading" "$file" "$base" \
    "$(page "$one" "")" "$(page "$two" "")" \
    "$(page "$one$two" "")" "$(page "$two$one" "")"
  new="### Fixed$nl$nl"
  check "both open the same new heading" "$file" "$base" \
    "$(page "" "$new$one$nl")" "$(page "" "$new$two$nl")" \
    "$(page "" "$new$one$two$nl")" "$(page "" "$new$two$one$nl")"
  check "entries under different headings" "$file" "$base" \
    "$(page "$one" "")" "$(page "" "$new$two$nl")" \
    "$(page "$one" "$new$two$nl")" "$(page "$one" "$new$two$nl")"
done

[[ $fail == 0 ]] || exit 1
echo "check-changelog-merge: entries added side by side merge whole in both changelogs"
