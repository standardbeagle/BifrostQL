#!/bin/bash
# Render BifrostQL demos on a fleet runner (build3 by default), booked, one at a time.
#
#   site/videos/remote.sh sync                       # rsync this checkout + the agnt engine to the runner
#   site/videos/remote.sh run '<command>'            # sync, then run a command in the remote checkout, booked
#   site/videos/remote.sh render <demo> [flags]      # voice here, sync, build + record + assemble there, copy back
#
# Narration is synthesized HERE (agnt-engine.mjs voice, under `beaglectl secret
# run MINIMAX_AUTH_TOKEN`), so the MiniMax key never leaves this machine: the
# runner only sees the voice cache. The remote checkout is a plain copy (rsync,
# gitignore-filtered) with its own node_modules, bin/obj and wwwroot that
# persist between renders; `git init` once there lets scripts/build-ui-spa.sh
# hash its inputs. The engine is copied read-only from the agnt checkout.
#
# Env: BIFROST_VIDEO_HOST (build3), RENDER_CORES (8), RENDER_MEM (6G), AGNT_ENGINE.
set -euo pipefail
H=${BIFROST_VIDEO_HOST:-build3}
RD=work/scratch/bifrost-videos
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
engine=${AGNT_ENGINE:-$HOME/work/core/agnt/site/screenshots/engine}
CORES=${RENDER_CORES:-8}
MEM=${RENDER_MEM:-6G}

sync() {
  ssh "$H" "mkdir -p $RD/repo $RD/agnt/site/screenshots && cd $RD/repo && { [ -d .git ] || git init -q; }"
  # git's own view of the checkout (tracked + untracked, ignored excluded):
  # rsync's gitignore merge reads `!` as "clear the list", not negation.
  (cd "$repo" && git ls-files -z --cached --others --exclude-standard) \
    | rsync -az --from0 --files-from=- "$repo/" "$H:$RD/repo/"
  # The demos' voice caches (gitignored, so not in the pass above).
  for c in "$repo"/site/videos/demos/*/out/.work/cache; do
    [ -d "$c" ] || continue
    rel=${c#"$repo"/}
    ssh "$H" "mkdir -p $RD/repo/$rel"
    rsync -az "$c/" "$H:$RD/repo/$rel/"
  done
  rsync -az --delete "$engine/" "$H:$RD/agnt/site/screenshots/engine/"
  # Playwright for the engine: the shared agnt render tree's install, linked.
  ssh "$H" "[ -e $RD/agnt/site/node_modules ] || ln -s \$HOME/work/scratch/agnt-demos/site/node_modules $RD/agnt/site/node_modules"
}

remote() { # remote <name> <command>: run booked in the remote checkout
  ssh "$H" "cd $RD/repo && export AGNT_ENGINE=\$HOME/$RD/agnt/site/screenshots/engine PATH=\$HOME/.local/bin:\$PATH && fleet-run hold --name 'bifrost-video:$1' --kind job --cores $CORES --mem $MEM -- bash -lc $(printf %q "$2") </dev/null"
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
    remote "$demo" "flock /tmp/bifrost-video-render.lock node site/videos/agnt-engine.mjs render $demo $*"
    mkdir -p "$here/demos/$demo/out"
    rsync -az "$H:$RD/repo/site/videos/demos/$demo/out/" "$here/demos/$demo/out/" --exclude '.work'
    echo "RENDERED $here/demos/$demo/out/$demo.webm"
    ;;
  *) sed -n '2,8p' "$0"; exit 2 ;;
esac
