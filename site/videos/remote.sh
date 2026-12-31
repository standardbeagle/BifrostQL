#!/bin/bash
# Render BifrostQL demos on a fleet runner (build3 by default), booked, one at a time.
#
#   site/videos/remote.sh sync                       # rsync this checkout + the agnt engine to the runner
#   site/videos/remote.sh run '<command>'            # sync, then run a command in the remote checkout, booked
#   site/videos/remote.sh render <demo> [flags]      # voice here, sync, build + record + assemble there, copy back
#
# A demo with a before.ref (a commit SHA) also gets that commit's tree on the
# runner, beside the checkout, for a before/after film (see sync()).
#
# Narration is synthesized HERE (agnt-engine.mjs voice, under `beaglectl secret
# run MINIMAX_AUTH_TOKEN`), so the MiniMax key never leaves this machine: the
# runner only sees the voice cache. The remote checkout is a plain copy (rsync,
# gitignore-filtered) with its own node_modules, bin/obj and wwwroot that
# persist between renders; `git init` once there lets scripts/build-ui-spa.sh
# hash its inputs. Each local checkout (worktree) gets its own remote copy,
# named after the checkout's directory, so two checkouts never render each
# other's files. A manifest of the files last synced lets the next sync delete
# the ones this checkout no longer has.
#
# The engine is pinned: AGNT_REF (a commit in the agnt checkout) is exported
# with `git archive` into a local copy, and that copy is what `voice` runs and
# what the runner gets, never the agnt working tree. Its SHA goes in the
# engine copy (.agnt-sha) and agnt-engine.mjs prints it at the top of every
# voice and render log. AGNT_ENGINE (a plain engine directory) overrides the
# pin for engine development only.
#
# Env: BIFROST_VIDEO_HOST (build3), RENDER_CORES (3), RENDER_MEM (5G, about 1.5x the measured peak),
#      AGNT_REF (dc230ac3), AGNT_REPO (~/work/core/agnt), AGNT_ENGINE.
set -euo pipefail
H=${BIFROST_VIDEO_HOST:-build3}
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
RD=work/scratch/bifrost-videos/$(basename "$repo")
AGNT_REF=${AGNT_REF:-dc230ac3}
AGNT_REPO=${AGNT_REPO:-$HOME/work/core/agnt}
if [ -n "${AGNT_ENGINE:-}" ]; then
  engine=$AGNT_ENGINE
else
  sha=$(git -C "$AGNT_REPO" rev-parse --verify "$AGNT_REF^{commit}")
  pinned=${TMPDIR:-/tmp}/bifrost-agnt-engine-$sha
  if [ ! -f "$pinned/engine/.agnt-sha" ]; then
    rm -rf "$pinned" && mkdir -p "$pinned"
    git -C "$AGNT_REPO" archive "$sha" site/screenshots/engine | tar -x -C "$pinned" --strip-components=2
    echo "$sha" > "$pinned/engine/.agnt-sha"
  fi
  engine=$pinned/engine
  export AGNT_ENGINE=$engine # for `voice`, run here
fi
CORES=${RENDER_CORES:-3}
MEM=${RENDER_MEM:-5G}

# One sync of this checkout at a time: they share the runner's copy and its
# manifest, and two at once delete each other's files there.
sync() {
  local lock=${TMPDIR:-/tmp}/bifrost-video-sync-$(basename "$repo").lock
  ( flock 9; sync_files 9>&- ) 9> "$lock"
}

sync_files() {
  ssh "$H" "mkdir -p $RD/repo $RD/agnt/site/screenshots && cd $RD/repo && { [ -d .git ] || git init -q; }"
  # git's own view of the checkout (tracked + untracked, ignored excluded):
  # rsync's gitignore merge reads `!` as "clear the list", not negation.
  list=$(mktemp)
  # A tracked file deleted here but not yet staged is still listed: leave it out.
  (cd "$repo" && git ls-files -z --cached --others --exclude-standard |
    while IFS= read -r -d '' f; do if [ -e "$f" ] || [ -L "$f" ]; then printf '%s\0' "$f"; fi; done) > "$list"
  rsync -az --from0 --files-from="$list" "$repo/" "$H:$RD/repo/"
  # Files the last sync sent that this checkout no longer has (deleted or
  # renamed here) go too: a stale test or source file breaks the remote build.
  tr '\0' '\n' < "$list" | LC_ALL=C sort > "$list.txt"
  rsync -az "$list.txt" "$H:$RD/sync-manifest.new"
  ssh "$H" "cd $RD && touch sync-manifest && LC_ALL=C comm -23 sync-manifest sync-manifest.new | (cd repo && xargs -r -d '\n' rm -f --) && mv sync-manifest.new sync-manifest"
  rm -f "$list" "$list.txt"
  # The demos' voice caches and recorded clips (gitignored, so not in the pass above).
  for c in "$repo"/site/videos/demos/*/out/.work/cache "$repo"/site/videos/demos/*/out/clips; do
    [ -d "$c" ] || continue
    rel=${c#"$repo"/}
    ssh "$H" "mkdir -p $RD/repo/$rel"
    rsync -az "$c/" "$H:$RD/repo/$rel/"
  done
  rsync -az --delete "$engine/" "$H:$RD/agnt/site/screenshots/engine/"
  # A demo that films an older build beside this one names its commit in
  # demos/<name>/before.ref (a full SHA). That commit's tree goes beside the
  # checkout as before-<sha> (git archive, once; never changed after), with
  # `git init` so scripts/build-ui-spa.sh can hash its inputs. The demo's
  # stage builds and runs it from there.
  for ref in "$repo"/site/videos/demos/*/before.ref; do
    [ -f "$ref" ] || continue
    sha=$(tr -d '[:space:]' < "$ref")
    git -C "$repo" cat-file -e "$sha^{commit}"
    if ! ssh "$H" "[ -f $RD/before-$sha/.before-sha ]"; then
      ssh "$H" "rm -rf $RD/before-$sha && mkdir -p $RD/before-$sha"
      git -C "$repo" archive "$sha" | ssh "$H" "tar -x -C $RD/before-$sha && cd $RD/before-$sha && git init -q && echo $sha > .before-sha"
    fi
  done
  # Playwright for the engine: the shared agnt render tree's install, linked.
  ssh "$H" "[ -e $RD/agnt/site/node_modules ] || ln -s \$HOME/work/scratch/agnt-demos/site/node_modules $RD/agnt/site/node_modules"
}

remote() { # remote <name> <command>: run booked in the remote checkout
  # The turn comes before the booking: a run that waits for another film holds no
  # cores. The render lock inside the booking stays, for checkouts without the turn;
  # taking that one first would hold it while waiting for cores they have booked.
  ssh "$H" "cd $RD/repo && export AGNT_ENGINE=\$HOME/$RD/agnt/site/screenshots/engine PATH=\$HOME/.local/bin:\$PATH && flock -o /tmp/bifrost-video-turn.lock fleet-run hold --name 'bifrost-video:$1' --kind job --cores $CORES --mem $MEM -- bash -lc $(printf %q "$2") </dev/null"
}

cmd=${1:-}; shift || true
case "$cmd" in
  sync) sync ;;
  # The same lock as render: stage ports (5321-5324 ...) are fixed per demo.
  run) sync; remote run "flock /tmp/bifrost-video-render.lock bash -c $(printf %q "$1")" ;;
  render)
    demo=$1; shift
    if [ -n "${MINIMAX_API_KEY:-${MINIMAX_AUTH_TOKEN:-}}" ]; then node "$here/agnt-engine.mjs" voice "$demo"
    else echo "no MiniMax key in env: using the existing voice cache (wrap in beaglectl secret run MINIMAX_AUTH_TOKEN -- to synthesize)"; fi
    sync
    # Ports a demo declares are flocked so two renders of demos sharing a port serialise.
    # The stage builds first (its upstream in build-only mode), then records with
    # the builds skipped: the engine allows an upstream only 20 s to serve its
    # frame page, and a cold build takes minutes.
    up=site/videos/demos/$demo/upstream.mjs
    remote "$demo" "flock /tmp/bifrost-video-render.lock bash -c 'set -e; if [ -f $up ]; then BIFROST_STAGE_BUILD_ONLY=1 node $up; export BIFROST_STAGE_SKIP_BUILD=1; fi; node site/videos/agnt-engine.mjs render $demo $*'"
    mkdir -p "$here/demos/$demo/out"
    rsync -az "$H:$RD/repo/site/videos/demos/$demo/out/" "$here/demos/$demo/out/" --exclude '.work'
    echo "RENDERED $here/demos/$demo/out/$demo.webm"
    ;;
  *) sed -n '2,9p' "$0"; exit 2 ;;
esac
