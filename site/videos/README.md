# Demo-video harness

New films use the agnt engine: see
[Narrated demos on the agnt engine](#narrated-demos-on-the-agnt-engine-demos).
The older Piper harness (`capture.mjs`, described first below) is being retired.
It gets no new scenes, and each of its clips goes when the film that replaces
it is published.

Generates the narrated demo recordings embedded in the docs. Every clip is the
real application driven by Playwright's bundled Chromium against a seeded
database — nothing is hand-recorded, staged against mock data, or edited by
hand.

Output lands in `site/public/videos/` as `<scene>.webm` plus a final-frame
`<scene>-poster.png`, and is embedded through
`site/src/components/DemoVideo.astro`.

## Regenerate

```bash
node site/videos/capture.mjs              # every scene
node site/videos/capture.mjs workbench-sql # one or more scene ids
```

The harness builds and starts the apps it needs, drives them, synthesizes the
narration, muxes, writes the posters, and stops the processes it started. A
clean checkout reproduces every committed video from that one command.

Workbench scenes rebuild the frontend (`scripts/build-ui-spa.sh`, which builds
the SPA's workspace dependencies in topological order first) before starting the
host. `src/BifrostQL.UI/wwwroot/assets` is gitignored build output that the
.NET build copies but does not produce, so recording against whatever bundle
happens to be on disk is how you end up with a grid full of `NULL`: an
out-of-date bundle drops every non-key column from the generated query.

### Prereqs

| Need | Default | Override |
|------|---------|----------|
| `ffmpeg` + `ffprobe` on `PATH` | — | — |
| `sqlite3` on `PATH` | — | — |
| Piper TTS | `~/tools/piper` (binary `piper/piper`, voice `en_US-lessac-medium.onnx`) | `PIPER_HOME`, `PIPER_MODEL` |
| Playwright Chromium | `pnpm --dir docs exec playwright install chromium` | — |
| .NET SDK with the `net10.0` targeting pack | — | — |

Ports 5301 (host) and 5310 (workbench) must be free; override with
`BIFROST_DEMO_HOST_PORT` / `BIFROST_DEMO_UI_PORT`.

## How it works

1. **Narration first.** `narration/<scene>.txt` holds one beat per non-comment
   line. Piper synthesizes each beat to a wav, cached by text hash so a re-run
   that only changed the driving script does not re-synthesize.
2. **Capture.** Each scene gets its own browser context recording a 1280×800
   webm. Beat *N* of the script pairs with beat *N* of the scene's `beats`
   array; a count mismatch is a hard error, so a reordered script cannot
   silently narrate the wrong action. Each beat holds until its narration has
   finished speaking.
3. **Align audio to video, not the reverse.** The narration track is assembled
   from the beat start times *actually observed during the recording*. If a UI
   action runs long, the video and the narration shift together instead of
   drifting apart.
4. **Mux and poster.** `ffmpeg -c:v copy -c:a libopus`, then the scene's last
   on-screen frame scaled to 960px wide as the poster.

Working files (seeded database, wavs, raw webm, app logs) go to
`site/videos/.work/`, which is gitignored. App logs land in
`.work/host.log` and `.work/ui.log` — check them first when a scene fails to
start.

## Scenes

| Scene | App | Shows |
|-------|-----|-------|
| `workbench-grid` | `BifrostQL.UI` headless | Schema sidebar, data grid, server-side paging, grouping by column |
| `workbench-pivot` | `BifrostQL.UI` headless | Pivot wells → server-computed cross tabulation → save |
| `workbench-charts` | `BifrostQL.UI` headless | Aggregate chart, chart type, save, dashboard tile, reopen |
| `workbench-visualize` | `BifrostQL.UI` headless | Grid filter → Visualize → chart builder pre-populated with the same filter → save |
| `workbench-sankey` | `BifrostQL.UI` headless | Sankey flow between two categorical dimensions (e-commerce dataset: searched vs purchased category) |
| `workbench-sankey-dashboard` | `BifrostQL.UI` headless | Measure switch (count → sum of revenue), dashboard tile bound to the saved chart, band click drills to the filtered grid |
| `workbench-json` | `BifrostQL.UI` headless | JSON documents in the grid: hover preview, side panel, full screen, Format, save (IoT dataset) |
| `workbench-attachments` | `BifrostQL.UI` headless | Images and PDFs stored as blobs: inline preview, row navigation, Download (IoT dataset) |
| `workbench-validation` | `BifrostQL.UI` headless | Schema-derived validation in the edit dialog (CRM dataset: NVARCHAR(12) length cap, DECIMAL(7,2) precision refusal, SMALLINT range refusal, clean save) |
| `workbench-sql` | `BifrostQL.UI` headless | Raw SQL console over the desktop bridge |
| `workbench-erd` | `BifrostQL.UI` headless | ER diagram: foreign keys, collapsed junction, column expand, N-hop filter, click-to-open |
| `mcp-tools` | `BifrostQL.Host` + MCP HTTP | Live MCP session in a rendered console: initialize, tools/list, real query/aggregate/search calls |
| `mcp-opencode` | `BifrostQL.Host` + MCP HTTP + OpenCode | A real coding agent (DeepSeek v4 Flash via OpenRouter) answers a data question through the bifrost tools; closes with an on-camera sqlite verification (needs OPENROUTER_KEY) |
| `chat-connectors` | `BifrostQL.Host` (ChatDemo) + chat SPA | Chat over the database: explore tool chips, media grid from blobs, plan proposal approved (needs an API key, below) |

The workbench scenes use Quick Start's **full** blog dataset (500 posts), so
grouping and pivoting have something to show.

The workbench scenes run Quick Start once off-camera PER DATASET and replay the
resulting session into each scene, so every recording opens straight into the
editor instead of narrating the same 20-second database build five times. Most
scenes share the blog session (`ui: true`); a scene that names a dataset
(`ui: 'ecommerce'`, the sankey scene) gets its own off-camera Quick Start.

The headless workbench is started with `--enable-http-bridge`. Without it the
SQL console never mounts, because that pane runs over the desktop bridge rather
than the HTTP/GraphQL surface.

## Scenes deliberately omitted

**MCP tools** used to be listed here (stdio had no browser surface, and a staged
terminal would have been fake). The Streamable HTTP transport now gives a
driveable surface: the `mcp-tools` scene renders a console page and performs
the REAL JSON-RPC session against the running host while recording — every
displayed response is the live server's answer, so the no-staging rule holds.

**The chat scene calls a real model.** `chat-connectors` refuses to run without
a key: `ANTHROPIC_API_KEY` (direct Anthropic), or `OPENROUTER_KEY` (routed
through OpenRouter's Anthropic-compatible endpoint via the chat module's
`BaseUrl` override). Keys come from the environment or a git-ignored repo-root
`.env.local`; they flow into child process environments only and are never
logged. Its
narration deliberately never quotes model output — it describes the mechanics
(tool chips, the media route, the proposal card), which are on screen whatever
the model happens to say.

The ER diagram used to be listed here: the pane could not load because the
`singleJoins` projection in `src/BifrostQL.Core/Resolvers/MetaSchemaResolver.cs`
did not populate the `isPolymorphic`, `polymorphicTypeColumn`, and
`polymorphicTypeValue` fields that the SDL declares on `dbJoinSchema` and that
`ErdPane.tsx` selects, so the pane rendered `Could not load diagram: Error
trying to resolve field 'isPolymorphic'`. That defect is fixed and the scene is
recorded. (`dbJoinSchema.metadata` is still unpopulated in both projections and
will fail the same way if it is ever requested.)

## Narrated demos on the agnt engine (`demos/`)

The longer product films (60-90 s, a voice, a coding-assistant lane, split
screens) use agnt's scripted demo engine instead of `capture.mjs`. The engine
stays in the agnt checkout (`~/work/core/agnt/site/screenshots/engine`, or
`AGNT_ENGINE`); nothing here copies or patches it. This directory holds the
demos, the stage that runs BifrostQL behind them, and two thin wrappers:

| File | What it does |
|---|---|
| `agnt-engine.mjs voice\|render\|publish <name>` | Synthesize the narration, record + assemble, copy the film, its poster and its captions to `site/public/videos/` |
| `house.json` | The settings every film shares: viewport, zoom, frame rate, caption band, strict lint, brand, end card, voice |
| `spec.mjs` | Merges a demo's `demo.json` over `house.json` (the demo wins) |
| `remote.sh sync\|run\|render` | The same on a fleet runner (build3), booked through `fleet-run hold --kind job` |
| `stage/stage.mjs` | Databases, hosts, the desktop UI, Vite, the frame page the engine records |
| `stage/take.mjs` | Helpers for a segment: the stage's actions, split screen, the lane log |
| `stage/dry-run.mjs <name>` | Run a segment against its live stage without the engine (minutes, not a render) |
| `stage/doors.mjs` | A host's front doors through real clients: the take's certificate and login secrets, psql, redis-cli and curl on OData |
| `stage/schema-page.mjs` | A dark SSMS-style page of a SQL Server schema (tables, keys, row counts) |
| `stage/console-page.mjs` | Pages in large type: a GraphQL/SQL console whose Run button sends the real request, a settings file and a source excerpt read from disk |
| `stage/shop-assistant.mjs` | The Shop database behind `hosts/McpHost`, and real coding-assistant sessions over its MCP server, one per person |
| `stage/assistant.mjs` | One headless Claude Code session with a single MCP server, and the page that shows its steps |
| `stage/mcp-client.mjs` | A small MCP client over Streamable HTTP, for takes that show the raw calls |
| `stage/shop-chat.mjs` | The Shop database behind `hosts/ChatHost`, and real chats held with its chat endpoints |
| `stage/shop-app.mjs` | The shop's own web app: the orders page with the chat panel beside it |
| `stage/model-proxy.mjs` | Lets a chat host on the runner call a real model while the model key stays on your machine |
| `assets/sb-logo-light.png` | The band logo every demo uses |

Takes, the voice cache and stage logs live in `demos/<name>/out/` (gitignored).
Only the published `<name>.webm`, `<name>-poster.png` and `<name>.vtt` in
`site/public/videos/` are committed.

### Add a demo

```
demos/<name>/
  demo.json          # the spec: segments, narration, card
  upstream.mjs       # the stage for this film (spawned by the engine)
  segments/film.mjs  # the take: export default async function run(d)
  db/                # schema + seed, if it needs its own data
  app/               # a web app the film builds, if any
```

Start from `demos/build-from-legacy-db/`. `demo.json` holds only the
story: `name`, `posterAt`, `setup`, the segments and the narration lines. The
rest comes from `house.json`: `viewport` 1920x1080, `uiZoom` 1.5 (apps render
at 1280x720 CSS px, legible at 1080p), `fps` 30, `captionBand` 100,
`lint.strict`, the band `brand`, `cardBrand`, the voice, and the end card's
length, kicker and `cta` (for the segment with id `card-outro`). A demo that
needs another value sets just that key. The film is one `raw` browser
segment pointed at the stage's frame page (`setup.upstream` + `waitFor`, no
`proxy` block: BifrostQL runs without the agnt proxy in front of it) and ends
at a mark (`"endAt": "mark:tagline-0.7"`; it must fall inside the take,
within 0.5 s of its end), followed by the end card
(`{"id": "card-outro", "title": …, "sub": …}`).
The payoff line sits on the card (`"at": "card-outro+0.35"`); the house
settings allow a 5 s card (`lint.maxOutro`). A `coldopen` segment (`from: "film"`,
`at: "mark:<climax>-1.6"`, `dur` up to 4, `push` above 1 so it is not a
still) opens on the climax before the story starts.

### The stage

`upstream.mjs` calls `runUpstream(name, workDir, async (stage) => …)`, which
builds a `Stage`, runs the callback, serves the frame page and tears it all
down on SIGTERM (processes killed, databases dropped).

- `stage.build({projects, spa, pnpm})`: `dotnet build` (sized to
  `FLEET_RUN_CORES`), `scripts/build-ui-spa.sh` with `spa`, and a frozen
  `pnpm install` with `pnpm` (a demo's Vite app that imports workspace
  packages from source). `BIFROST_STAGE_SKIP_BUILD=1` skips it;
  `BIFROST_STAGE_BUILD_ONLY=1` builds and exits. `remote.sh render` builds
  first and records with the build skipped, so a cold build (any render
  after a rebase takes minutes) never runs inside the engine's wait for the
  frame page. That wait is `setup.upstreamReadyMs` in demo.json (engine
  default 20000); a demo that seeds a large database raises it, and a
  timeout names the key.
- `stage.database(engine, purpose, {schema, seed})`: a database on the shared
  test containers (`sqlserver` 51433, `postgres` 55440, `mysql` 53306) under a
  TestDatabases-style `bft_…` name, so the test sweep reaps one a crashed take
  leaves. `{name: 'Hartwell'}` gives it a fixed name instead, for a film whose
  viewer reads the database name (the desktop UI and its commands show it): a
  leftover from a crashed take is dropped first, and renders hold a lock, so
  one take at a time uses it (SQL Server only). `db.sql(text)` runs SQL through
  `docker exec`. A stopped test container is started first (the runners stop
  one nothing has used for a while). `stage.sqliteDb(file)` for SQLite.
- `stage.startHost(id, {db, port, metadata, settings, project})`: a host
  (default `src/BifrostQL.Host`) with its own `appsettings.json` in a per-take
  content root. `restartHost(id, {metadata})` restarts it with new metadata.
  Both return `readyMs` (measured to the first good GraphQL answer) and
  `command`.
- `signedIn({issuer, audience, people: {ana: {name, roles, claims}}})`: the
  people a film signs in as, each with a real token. Spread its `host` into
  `startHost` (auth on, the key made for this take and only in the host's
  environment) and pass `headers.ana` as `readyHeaders`.
- `stage.consoleActions({db, graphql, people})`: the console page's actions:
  `sql`, `sql-rows` (a SELECT, rows by column name), `claims`, and
  `graphql-ana` for each person. SQL Server only.
- `stage.vaultAdd(id, {db, name})` + `stage.startUi(id, {port, connect: false})`:
  the desktop UI (`bifrostui --headless`) with the database saved in its vault,
  so the welcome screen shows it and one click connects. That is a real first
  run. Started with a connection string instead (`connect: true`), the server
  is bound and a fresh tab opens straight on that database's editor.
- `stage.startVite(id, {config, port})`: a demo's own web app on the
  workspace's Vite. See `demos/build-from-legacy-db/app/vite.config.mjs` for
  aliasing `@bifrostql/react` to its source.
- `stage.routes[path]`: extra pages beside the frame (the legacy schema view).
- `stage.actions[name] = async (body) => result`: what the take triggers on
  camera (`POST /__stage/<name>`), e.g. start the UI, restart the host, run SQL.
  Anything the film claims to start starts here, during the take, so its timing
  is real.
- `stage.serveFrame(port, {main})`: the page the engine records. Its main
  iframe is named `app`; the segment says `"contentFrame": "app"`, so
  `d.click`, `d.label`, `d.focus`, `d.lane` and `d.wipe` work on a raw
  segment. `window.__stage.split(url, frac)` opens a second app on the
  right (`sideFrame(d)` returns its Playwright frame). Close the lane before
  splitting: the lane writes inline styles on the main iframe.
  `preloadSide(d, url, 0)` then `window.__stage.solo()` gives the side app the
  whole frame, ready: the way to show the desktop UI full frame after setting
  it up off camera.
- `showMain(d, url, ready)` (from `stage/take.mjs`) holds a still of the frame
  over the apps until `ready` holds, so a navigation never shows a blank
  frame. `preloadSide(d, url, frac)` loads the split's second app off screen
  at its final width: get it ready with raw Playwright (`dispatchEvent`,
  `fill`, `press`; it is off camera, so not `d.click`) while the main app is
  on camera, and `split()` then reveals it ready. `window.__stage.cover(still)`
  / `uncover()` do the same for any other reload.
- `stage/console-page.mjs`, served as `stage.routes`: `consolePage()` is a
  request console. The take sets a request (`window.consoleSet({action,
  request, hero})`, where `action` is a stage action that sends it: a
  GraphQL proxy or a SELECT) and clicks **Run** on camera; every click is a
  real re-run, `window.consoleRuns` counts them and `window.consoleLast` is
  the answer to assert on. `hero` lifts one value (a JSON path, a column of
  the first row, or the first error) into a readout big enough to hold full
  frame. `settingsPage()` and `sourcePage()` show a settings section or
  chosen source lines read from disk when the page loads; `window.mark(i)`
  highlights a marked line, so no tag covers the code beside it.
  `clipPage(src, {chip})` plays a recording of a real program (paused until
  `window.clipPlay()`, `window.clipTime()` for cues), `rulePage()` shows one
  settings line in display type, and `diagramPage(state, db)` draws one
  database feeding the desktop UI and a host from the stage's state
  (`window.draw(n)` reveals it in steps).
- A program that cannot run on the stage (a Windows desktop app) is recorded
  where it runs and played as a clip (`clipPage`; `clipSeek(t)` resolves once a seek lands, and the stage serves binary routes with byte ranges, which Chromium needs to seek): `demos/build-from-legacy-db/legacy-app/`
  is a sample WinForms app and `record.ps1` records it in a Windows desktop
  session (ffmpeg gdigrab, real mouse and keyboard input). Lease the box with
  `beaglectl fleet lease win-e2e`, start the task with `schtasks /it` (an ssh
  session has no desktop), and give the app its database through
  `ssh -R 127.0.0.1:51433:127.0.0.1:51433` from the runner whose test
  container holds it (build3, not the agent hub): loopback to loopback, so no
  listener widens. The clip goes in `demos/<name>/out/clips/` (gitignored;
  `remote.sh sync` carries it).
- `dblclick(d, target)` double-clicks with the visible cursor (the desktop
  grid edits a cell on double-click; `Save all` writes the staged edits).

For the other films: multi-tenant (two `startHost` with different metadata or
auth settings), bulk insert and RESP (a host with those adapters in
`settings`, a lane showing the real client output), UI features (`startUi`
with `httpBridge: true` for the SQL console).

### Films with a model in them

The answers in these films are a real model's, collected while the stage comes
up and shown at the voice's pace. The take checks every claim the voice makes
against that session's answers and tool results, and throws when one doesn't
hold. A take can therefore fail on a wording the model picked that day; run it
again, or make the claim one that holds however the model puts it.

- The MCP films run Claude Code on the runner, with its own login.
  A session whose answer names the recording's temporary folder is asked again,
  at most twice.
- These films need `AGNT_REF=13d0a17315` or later: that engine keeps the space
  before `.NET` in a caption.
- The chat films (`claude-tools`, `chat-in-your-app`, `ai-change`) need the
  proxy running while they render, in a second terminal:
  `beaglectl secret run OPENROUTER_API_KEY -- node site/videos/stage/model-proxy.mjs`.
  It listens on port 5440, so only one of them can render at a time.

### Writing the take

Every claim is measured during the take, and the take throws when it does
not hold (row counts, ready times, the value in SQL after an edit). The lane
(`new Lane(d)` from `stage/take.mjs`) is a terminal or a coding assistant's
session; it shows only steps the take really performed, with their real
output. Its title names what it is (`Terminal`, or the assistant's session)
without harness words: no "scripted", "test" or "started on camera" on
screen, and no `bft_…` name (use a fixed database name). Never call the
assistant an "agent" in a narration line or HUD title (the strict lint flags
it). Do not render fake apps: a legacy app on screen is a real program,
recorded running, and the narration says it is a sample.

Iterate on the take with the dry run before rendering. It brings the stage
up, opens the frame page at 1280x720 and runs the segment with a stand-in
driver whose clicks are real mouse clicks at the target's centre; narration
and stagecraft are skipped, a screenshot is saved at each `d.say`
(`out/dry-run/`), and a failure saves the frame and its aria snapshot:

```bash
site/videos/remote.sh run 'node site/videos/stage/dry-run.mjs <name>'
```

Traps the pilot hit, all caught by the dry run:

- `bifrostui "<connection>"` (`startUi` with `connect: true`) opens a fresh
  tab on that database, and a URL naming a table (`/<table>?cf=…`) opens on
  that grid. Its "Go back" button does not return to the grid you came
  from; navigate by clicking its nav links.
- To show another app's write in the desktop grid, press its **Refresh
  rows** toolbar button (a real re-read) and assert the new value: the take
  must throw if it is stale. Never reload the frame to get there. The other
  way round, an edit saved in the grid shows in a GraphQL console when Run
  is pressed again.
- Wide grids put the last columns off screen: `scrollIntoViewIfNeeded()` a
  target before `d.click` or `d.label` (the engine refuses to click what the
  camera cannot see). In a half-width split, scroll the desktop grid to the
  column you are proving. Its "Toggle sidebar" button closes the table
  list below 768 px (fixed in edit-db: it used to blank the grid).
- A close-up on part of a page: `d.frame([onPage(d, {x, y, width, height})])`
  with the page's own CSS px (1280 wide). A plain rectangle counts in film px
  (1920 wide) and through the current camera, so without `onPage` the shot
  lands too far left. The dry run has no camera: check close-ups in the render.
- `await d.push(...)` waits for the whole move. Start the opening push, let the
  first action run during it, and await it afterwards, or the film opens still
  and the lint stops it (`cold-open`).
- Hover-only buttons (the grid's "Edit row"): move the visible mouse there
  with `d.moveTo`; `locator.hover()` gets intercepted. The row's own
  "Edit row" locator misses; the frame-wide `.first()` after the hover hits.
- Filtering the desktop grid to one record: pick the column in the banner
  combobox (`selectOption({label: 'Item No'})`), fill `Search...` and press
  Enter, then wait for `Page 1 of 1` rather than a row count.
- Foreign keys: follow the cell's link (`a[href^="/tblItem/"]`), or "Open
  in side column". Menus such as Columns open with `d.click`. For positions
  of your own in a zoomed page use the driver's `d.boxOf(target)` (frame px
  under any `uiZoom`; `d.moveTo` and `d.drag` take targets too), never raw
  Playwright boxes.
- A side app loaded with `preloadSide` sits off screen, where Chromium
  stops animation frames: wait on it with the driver's
  `d.waitFor(fn, arg, {frame})`, which polls in child frames. Load a Vite app
  once early in the take, so the shown load is fast.
- The engine is pinned. `remote.sh` exports `AGNT_REF` (default `dc230ac3`,
  agnt's `main`; it voices "ID" as its letters) from `~/work/core/agnt` with
  `git archive`, runs `voice` on that copy and syncs it to the runner, so a
  render never picks up agnt's working tree. Every voice and render log
  starts with `agnt engine <sha>`. Bump `AGNT_REF` in `remote.sh` when you
  move to a newer engine; `AGNT_ENGINE=<dir>` bypasses the pin for engine
  development only.
- `lane.open(w)` / `lane.close()` open and close the lane (`d.lane(0)`
  removes its log and terminal). `lane.clear()` before a new section keeps
  the log short enough to read.
- Metadata that sets any policy key needs `policy-actions` too: a table with
  `policy-write-deny` alone has no allowed action and leaves the schema.
- Housekeeping that is not the story: avoid it on camera rather than cut
  it (a segment's `keep` ranges and `d.say` can be combined). The edit form no longer
  asks "Discard?" once an edit is put back (fixed in edit-db), so the pilot
  restores the field and Cancel closes it.
- When the take shows the product misbehaving, fix the product (its own
  commit, test and changelog entry) instead of filming around it. The
  pilot's two edit-db fixes came from dry-run screenshots.
- Proofs read better as stagecraft than as lane text: `d.label` the value
  on screen, `d.badge(big, sub, {mode: 'stamp'})` for a result from SQL.

### The voice

MiniMax `speech-2.8-hd`, voice `English_captivating_female1`, `speed` 1.15,
`pitch` -1, `timbre` -10. Pauses are written inline (`<#0.15#>`). Say
"BifrostQL" as written; it comes out "BY-frost-Q-L". Write "ID" the way the
script means it (`TenantId`, "tenant id"): the engine voices it as the letters
("Tenant I D") and the captions keep the script's spelling. Run `voice` first to see
each line's length. The key stays local:

```bash
beaglectl secret run MINIMAX_AUTH_TOKEN -- node site/videos/agnt-engine.mjs voice <name>
```

The wrapper maps `MINIMAX_AUTH_TOKEN` to the engine's `MINIMAX_API_KEY`.
Renders on a runner use the voice cache only, so the key never goes there.

### Render

Recording needs Playwright's Chromium, which the hub does not have. Render on
build3, one at a time (`remote.sh` takes a lock and books 8 cores / 5 GB, about 1.5x the measured peak; override with RENDER_CORES / RENDER_MEM):

```bash
beaglectl secret run MINIMAX_AUTH_TOKEN -- site/videos/remote.sh render <name>
site/videos/remote.sh render <name> --assemble-only     # re-cut without re-recording
node site/videos/agnt-engine.mjs publish <name>         # → site/public/videos/<name>.webm + poster
```

`remote.sh render` voices locally, syncs the checkout (git's file list) and
the engine, runs the take there, and copies `out/` back. Each checkout or
worktree syncs to its own directory on the runner
(`~/work/scratch/bifrost-videos/<checkout dir>`), and files deleted locally
are deleted there, so one checkout's files never break another's build. The
first render from a new worktree builds from scratch. Check
`out/.work/timing.txt`, the lint report and a contact sheet before publishing.

### The summit loop

Each film is judged by three models (Astra, Neon, Fable) with the `summit`
skill (dev-fleet plugin), against the same rubric every round so scores
compare. The rubric and packet tools come with the video brief (`kit/`):

1. Render, then `mkpacket.sh <demo-dir> r<N>` (contact sheets every 2 s,
   frames every 4 s, the spec, the take's code and the captions). It reads
   `renders/<name>.webm`: copy the new render there first, or it packs the
   previous round.
2. Score with the skill's panel, one call:
   `JUDGES="astra neon fable" bash <summit-dir>/summit.sh kit/rubric-summit.md
   kit/results-r<N> <packet>/packet.md <packet>/sheet-*.png <every other frame>`,
   then `python3 <summit-dir>/agg.py kit/results-r<N>` for the judge ×
   attribute table and medians. Astra runs on `openai/gpt-6.2-astra`, Neon on
   `agy --model gemini-4-neon-high` (if agy asks to sign in, the user has to;
   until then `kit/judge-agy.sh` runs it on build3), Fable on Claude Fable.
3. Triage: adopt what two or more judges raise; check each claim against the
   take and the product before acting on it; fix a product gap in the product
   (its own commit, with a test) rather than narrating around it; record what
   you reject and why. Target: median `overall` 9 with every attribute 8+,
   or stop after the round limit and name the attribute that held it back.

What moved the pilot's scores: one item followed from the schema to the
soft delete (not a feature tour), proofs on screen as labels and stamps
rather than lane text, no blank frames (`showMain`'s cover, `preloadSide`),
and no housekeeping on camera. What did not: more beats.
