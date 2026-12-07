// build-from-legacy-db: one continuous take on the stage's frame page.
//
//   1. BifrostQL itself: a live, filtered, sorted, paged query on Hartwell's
//      database through the host (Dana's token claims shown), defined in the
//      first seconds.
//   2. The hook: Hartwell's desktop app (a sample WinForms app, legacy-app/,
//      recorded running on Windows) refuses a reorder-point change, and the
//      rule is an `if` in a button handler.
//   3. The adopt path: the whole host (hosts/BifrostHost/Program.cs, the `dotnet
//      new bifrost` template's shape) and its appsettings.json.
//   4. The rule as metadata: beside a React screen on the host's hooks, the
//      dialog's rule goes into the settings as one line (write-requires:
//      purchasing); the host restarts, no build, and the screen locks the
//      column for Dana (her click says read-only).
//   5. The proof: Dana's write of the value the old app refused is refused by
//      policy and SQL is unchanged; Sam (role purchasing) sends the identical
//      request and SQL has it. Before / after, then the card.
//
// Everything on screen is real: the clip is a recording of the app running,
// played at real speed; the host starts and restarts during the take (its
// ready times are measured and shown); the console's Run button sends a real
// request each time and its SQL strip is a real read; the claims are decoded
// from the tokens the requests carry. The take throws when a claim does not
// hold.
import {stageClient, showMain, preloadSide, split, sideFrame} from '../../../stage/take.mjs';

const APP = 'http://127.0.0.1:5324';
// The clip starts with the edit dialog open, so the refusal lands early.
const CLIP_FROM = 2.6;
const CLIP_REFUSED = 5.3; // the stop box is up (clip time)
// The dialog and stop box in the clip, as fractions of its frame.
const CLIP_DIALOG = {x: 0.28, y: 0.36, w: 0.44, h: 0.60};

// The reorder point the old app refused (100 -> 50); both callers send it.
const REO = 50;

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const CONSOLE = `${stage.base}/console`;
  const cf = () => d.cf();
  // Cut to a new layout under a still of the current frame (no blank frames).
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const runBtn = () => cf().getByRole('button', {name: /^Run/});
  const runs = async (n) => cf().waitForFunction((k) => window.consoleRuns === k, n, {timeout: 15000});
  const consoleSet = (c) => cf().evaluate((x) => window.consoleSet(x), c);

  // The film opens on motion at once: the console is set and its request
  // writes itself in while the host starts and the take's checks run behind
  // the first line (recording starts before this script does).
  const hostP = stage.act('start-host'); // its measured ready time is shown with its code
  const {dana, sam} = await stage.act('claims');
  const q = `{\n  tblStock(filter: { whseCode: { _eq: "CLE" } },\n           sort: [itemNo_asc], limit: 3) {\n    total\n    data { itemNo qtyOnHand reorderPt }\n  }\n}`;
  await cf().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 20000});
  await d.stage();
  // Set and reveal in one step, so the request is never shown whole first.
  await cf().evaluate((x) => { window.consoleSet(x); window.consoleReveal(); },
    {title: 'GraphQL', endpoint: 'POST localhost:5323/graphql', caller: {name: 'Dana', role: 'warehouse', claims: dana},
      action: 'graphql-host', request: q, rows: {path: 'data.tblStock.data', total: 'data.tblStock.total'}});
  const n1 = d.say('n1', {wait: false});
  // A push in on the request as it writes itself in (the frame-diff check
  // that the film opens on motion needs a camera move, not thin text), then
  // back out before Run, which sits at the frame's right edge.
  const opened = d.push(cf().locator("#req"), {scale: 1.15, ms: 1500});

  // --- 1. BifrostQL itself: a live query on Hartwell's database -----------------------
  // The row the whole film follows: the first Cleveland stock row, the one
  // the legacy clip opens.
  const [{i: item, q: qty0, r: reorder0}] = await sqlRows(stage, "SELECT TOP 1 ItemNo AS i, QtyOnHand AS q, ReorderPt AS r FROM dbo.tblStock WHERE WhseCode='CLE' AND DeletedDt IS NULL ORDER BY ItemNo");
  must(item === 'AB-15329' && Number(qty0) === 41 && Number(reorder0) === 100, `the film's row is CLE/AB-15329, 41 on hand, reorder 100 (got ${item} ${qty0} ${reorder0})`);
  must(st.db.name === 'Hartwell' && st.db.tables === 6 && st.db.rows > 10000, `seeded Hartwell (${st.db.name}, ${st.db.tables} tables, ${st.db.rows} rows)`);
  must(dana.role?.includes('warehouse') && !dana.role?.includes('purchasing') && sam.role?.includes('purchasing'), `token roles (${JSON.stringify([dana.role, sam.role])})`);
  const host = await hostP;
  must(host.readyMs < 15000, `host ready in ${host.readyMs} ms`);
  await opened;
  // Run is pressed as the camera pulls back (no cursor trip), so the answer
  // lands during the move: a cursor crossing a still frame reads as a still
  // picture to the cold-open check, and the take passed or failed on noise.
  const back = d.unfocus({ms: 900});
  await cf().evaluate(() => document.getElementById('run').click());
  await back;
  await runs(1);
  const listed = await cf().evaluate(() => window.consoleLast);
  const [{n: cleRows}] = await sqlRows(stage, "SELECT COUNT(*) AS n FROM dbo.tblStock WHERE WhseCode='CLE' AND DeletedDt IS NULL");
  must(!listed.errors && listed.data?.tblStock?.data?.length === 3 && listed.data.tblStock.data[0].itemNo === item
    && Number(listed.data.tblStock.total) === Number(cleRows), `the generated query pages the Cleveland rows (${JSON.stringify(listed).slice(0, 240)}; SQL ${cleRows})`);
  await d.hideCursor();
  await d.badge('BifrostQL', 'open source · .NET · your database as a GraphQL API', {tone: 'info', mode: 'stamp', at: 'bottom', holdMs: 2600, sfx: false});
  await n1;

  // --- 2. The hook: the legacy app refuses, and why ------------------------------------
  await cut(async () => {
    await showMain(d, `${stage.base}/legacy-app`, () => window.clipReady === true, {cover: false});
    await cf().evaluate((t) => window.clipSeek(t), CLIP_FROM);
  });
  const clipRect = async () => {
    const bx = await cf().locator('#v').boundingBox();
    // object-fit: contain inside the element
    const ar = 1884 / 1046, w = Math.min(bx.width, bx.height * ar), h = w / ar;
    const x = bx.x + (bx.width - w) / 2, y = bx.y + (bx.height - h) / 2;
    return {x: x + CLIP_DIALOG.x * w, y: y + CLIP_DIALOG.y * h, width: CLIP_DIALOG.w * w, height: CLIP_DIALOG.h * h};
  };
  const pushed = d.push(await clipRect(), {scale: 1.5, ms: 1800});
  await cf().evaluate(() => window.clipPlay());
  const n2 = d.say('n2', {wait: false});
  await d.waitFor((t) => window.clipTime() >= t, CLIP_REFUSED, {timeout: 10000});
  await pushed;
  await n2;
  await d.hold('payoff: the legacy app refuses', 500);
  await cut(async () => {
    await showMain(d, `${stage.base}/legacy-source`, () => !!document.querySelector('[data-mark="0"]'), {cover: false});
  });
  await mark(0);
  await d.say('n3');
  // The web screen loads once off camera, so Vite has compiled it before it is shown.
  await preloadSide(d, `${APP}/`, 0.55);

  // --- 3. The adopt path: the whole host -----------------------------------------------
  await cut(async () => {
    await showMain(d, `${stage.base}/program`, () => !!document.querySelector('[data-mark="1"]'), {cover: false});
    await split(d, `${stage.base}/appsettings`, 0.58);
  });
  const side = await waitSide(d, (f) => f.url().includes('/appsettings'));
  await side.waitForSelector('[data-mark="0"]', {timeout: 10000});
  const n4 = d.say('n4', {wait: false});
  await mark(0); await d.sleep(1500);
  await mark(1); await d.sleep(1400);
  await side.evaluate(() => window.mark(0)); await d.sleep(1500);
  await side.evaluate(() => window.mark(1));
  await n4;
  // The web screen again, off camera at its split width (the settings page took the side frame).
  await preloadSide(d, `${APP}/`, 0.55);

  // --- 4. The rule as one line, beside the screen it locks ----------------------------
  const SETTINGS = `${stage.base}/settings`;
  await cut(async () => {
    await showMain(d, SETTINGS, () => !!document.querySelector('main .l'), {cover: false});
    await split(d, `${APP}/`, 0.55);
  });
  const app = await waitSide(d, (f) => f.url().startsWith(APP));
  const heading = (re) => d.waitFor((s) => [...document.querySelectorAll('th')].some((t) => new RegExp(s).test(t.textContent)), re.source, {frame: app, timeout: 20000})
    .catch(async () => { throw new Error(`take: web screen has no ${re} heading (${app.url()}: ${(await app.locator('body').innerText().catch(() => '?')).slice(0, 300)})`); });
  await heading(/Reorder at/);
  let heads = await app.locator('th').allInnerTexts();
  must(heads.some((h) => h.includes('Reorder at') && !h.includes('🔒')), `before the rule, Reorder at is editable (${heads.join('|')})`);
  const signedIn = app.getByTestId('signed-in');
  must(/Dana/.test(await signedIn.innerText()) && /warehouse/.test(await signedIn.innerText()), `the screen is signed in as Dana, warehouse (${await signedIn.innerText()})`);
  const n6a = d.say('n6a', {wait: false});
  await d.badge('React · @bifrostql/react', 'useDbSchema() · useBifrostTable()', {tone: 'info', mode: 'stamp', at: 'bottom', holdMs: 2600, sfx: false});
  await n6a;
  const n6 = d.say('n6', {wait: false});
  await d.sleep(300);
  const restarted = await stage.act('add-rule');
  must(restarted.readyMs < 15000, `host restarted in ${restarted.readyMs} ms`);
  // The file with the new line, run line empty until the line has typed in.
  await showMain(d, `${SETTINGS}?run=0`, () => !!document.querySelector('[data-mark="0"]'), {cover: false});
  await d.sleep(1500); // the new line types itself in
  await mark(0);
  await d.sleep(1600);
  await cf().evaluate((t) => window.setRun(t), restarted.line);
  // The web screen reloads on the restarted host under a still (no blank pane).
  await cut(async () => {
    await app.goto(`${APP}/`);
    await heading(/Reorder at.*🔒/);
  });
  await mark(0);
  heads = await app.locator('th').allInnerTexts();
  must(heads.some((h) => h.includes('Reorder at') && h.includes('🔒')), `after the rule, Reorder at is locked for this caller (${heads.join('|')})`);
  await n6;
  await d.hold('payoff: the rule beside its lock', 700);
  const n7 = d.say('n7', {wait: false});
  const lockRow = app.locator(`tr[data-row="${item}"]`);
  const lockCell = lockRow.locator('td[data-field="reorderPt"]');
  await d.frame([signedIn, app.locator('th', {hasText: 'Reorder at'}), lockCell], {pad: 36, ms: 700, max: 2.2});
  await d.click(lockCell, {after: 500});
  must(await lockRow.locator('input').count() === 0, 'the locked reorder point opens no editor for Dana');
  must(await lockCell.getByRole('status').isVisible(), 'the locked cell says it is read-only');
  await d.hideCursor();
  await n7;
  await d.hold('payoff: the locked cell', 500);
  await d.unfocus({ms: 300});

  // --- 5. The proof: the same write as Dana, then as Sam ------------------------------
  const mq = `mutation {\n  tblStock(update: {\n    whseCode: "CLE", itemNo: "${item}"\n    reorderPt: ${REO} })\n}`;
  const reoSql = `SELECT ReorderPt FROM dbo.tblStock WHERE WhseCode = 'CLE' AND ItemNo = '${item}'`;
  const check = {sql: reoSql, column: 'ReorderPt', label: 'SQL Server · ReorderPt'};
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.unsplit());
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await consoleSet({title: 'GraphQL', endpoint: 'POST localhost:5323/graphql', caller: {name: 'Dana', role: 'warehouse', claims: dana},
      action: 'graphql-host', request: mq, hero: {path: 'errors.0.message', label: 'Dana · warehouse', text: 'refused by policy'}, check});
  });
  must(Number(await cf().evaluate(() => window.consoleCheck)) === Number(reorder0), `the SQL strip reads ${reorder0} before Dana's write`);
  const n8 = d.say('n8', {wait: false});
  await d.sleep(1100);
  await d.click(runBtn(), {after: 150});
  await runs(1);
  const probe = await cf().evaluate(() => window.consoleLast);
  must(probe.errors?.length && /not permitted by authorization policy/.test(probe.errors[0].message), `host refuses the reorderPt write by policy (${JSON.stringify(probe).slice(0, 240)})`);
  must(Number(await cf().evaluate(() => window.consoleCheck)) === Number(reorder0), `ReorderPt still ${reorder0} in SQL after Dana's write`);
  await d.hideCursor();
  await n8;
  await d.sleep(300);
  // Sam in Purchasing: the identical request with his token goes through.
  // Dana's measured outcome stays in the footer beside his.
  const danaSql = await cf().evaluate(() => window.consoleCheck);
  await d.unfocus({ms: 300});
  await consoleSet({title: 'GraphQL', endpoint: 'POST localhost:5323/graphql', caller: {name: 'Sam', role: 'purchasing', claims: sam},
    action: 'graphql-host-purchasing', request: mq, hero: {path: 'data.tblStock', label: 'Sam · purchasing · rows updated'}, check,
    prior: {label: `Dana · warehouse · SQL ${danaSql}`, value: 'refused', bad: true}});
  const n9 = d.say('n9', {wait: false});
  await d.sleep(2600);
  await d.click(runBtn(), {after: 150});
  await runs(2);
  const ok2 = await cf().evaluate(() => window.consoleLast);
  must(!ok2.errors && Number(ok2.data?.tblStock) === 1, `Sam's write goes through, one row (${JSON.stringify(ok2).slice(0, 240)})`);
  must(Number(await cf().evaluate(() => window.consoleCheck)) === REO, `SQL has ${REO} after Sam's write`);
  await d.hideCursor();
  await n9;
  await d.hold('payoff: the right person, the same write', 1400);

  // Before / after: the `if` from the dialog's source, then the host's line.
  await cut(async () => {
    await showMain(d, `${stage.base}/rule`, () => typeof window.reveal === 'function', {cover: false});
  });
  const n10 = d.say('n10', {wait: false});
  await d.sleep(1100);
  await cf().evaluate(() => window.reveal());
  await n10;
  await d.hold('payoff: the rule moved to the server', 1400);
  d.mark('tagline');
}

// The side frame, once it exists (and, with `ok`, once it shows the right page).
async function waitSide(d, ok = () => true) {
  for (let i = 0; i < 200; i++) {
    const f = sideFrame(d);
    if (f && ok(f)) return f;
    await d.sleep(100);
  }
  throw new Error('take: side frame never loaded');
}

// Run SQL through the stage (the console's own action) and return its rows.
async function sqlRows(stage, sql) {
  return (await stage.act('sql-rows', {sql})).rows;
}
