// build-from-legacy-db: one continuous take on the stage's frame page.
//
//   1. The pain: Hartwell's desktop app (a sample WinForms app, legacy-app/,
//      recorded running on Windows) refuses a reorder-point change, and the
//      rule is an `if` in a button handler.
//   2. One command opens the same database in BifrostQL's desktop editor:
//      the rule lived in the app, not the database, so there the reorder
//      point changes (SQL checked).
//   3. Rules in metadata: a BifrostQL host on the same database and a React
//      screen on its hooks (their source shown). The old app's rule goes
//      into the host's settings as one line, write-requires: purchasing (the
//      host restarts, no build): the screen locks the column for Dana (a
//      warehouse token), the host refuses her write by policy and SQL is
//      unchanged; Sam (a purchasing token) makes the same write and SQL has
//      it. The `if` wipes into the rule's line.
//
// Everything on screen is real: the clip is a recording of the app running,
// played at real speed; the desktop UI and the host start during the take
// (their ready times are measured and shown); the console's Run button sends
// a real request each time; the SQL is a real query. The take throws when a
// claim does not hold.
import {stageClient, showMain, preloadSide, split, sideFrame, dblclick, secs} from '../../../stage/take.mjs';

const UI = 'http://127.0.0.1:5322';
const APP = 'http://127.0.0.1:5324';
// The clip starts with the edit dialog open, so the refusal lands inside 3 s.
const CLIP_FROM = 2.6;
const CLIP_REFUSED = 5.3; // the stop box is up (clip time)
// The dialog and stop box in the clip, as fractions of its frame.
const CLIP_DIALOG = {x: 0.30, y: 0.42, w: 0.40, h: 0.52};

// The reorder point the editor sets on the film's row (the value the old app refused).
const REO1 = 50;
// The reorder point Purchasing sets through the host.
const REO2 = 80;

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const CONSOLE = `${stage.base}/console`;
  const cf = () => d.cf();
  // Cut to a new layout under a still of the current frame (no blank frames).
  const cut = async (change) => {
    await d.unfocus({ms: 0});
    await d.clearLabels();
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const runBtn = () => cf().getByRole('button', {name: /^Run/});
  const hero = () => cf().getByTestId('hero');
  const runs = async (n) => cf().waitForFunction((k) => window.consoleRuns === k, n, {timeout: 15000});
  const consoleSet = (c) => cf().evaluate((x) => window.consoleSet(x), c);

  // The row the whole film follows: the first Cleveland stock row, the one
  // the legacy clip opens.
  const [{i: item, q: qty0, r: reorder0}] = await sqlRows(stage, "SELECT TOP 1 ItemNo AS i, QtyOnHand AS q, ReorderPt AS r FROM dbo.tblStock WHERE WhseCode='CLE' AND DeletedDt IS NULL ORDER BY ItemNo");
  must(item === 'AB-15329' && Number(qty0) === 41 && Number(reorder0) === 100, `the film's row is CLE/AB-15329, 41 on hand, reorder 100 (got ${item} ${qty0} ${reorder0})`);
  must(st.db.name === 'Hartwell' && st.db.tables === 6 && st.db.rows > 10000, `seeded Hartwell (${st.db.name}, ${st.db.tables} tables, ${st.db.rows} rows)`);

  // --- 1. The pain: the legacy desktop app ------------------------------------------
  await d.stage();
  await d.hideCursor();
  await cf().waitForFunction(() => window.clipReady === true, null, {timeout: 20000});
  await cf().evaluate((t) => window.clipSeek(t), CLIP_FROM);
  // Off camera, the web screen loads once now so Vite has compiled it when it
  // is shown (its host is not up yet).
  await preloadSide(d, `${APP}/`, 0.45);
  await cf().evaluate(() => window.clipPlay());
  const n1 = d.say('n1', {wait: false});
  const clipRect = async () => {
    const b = await cf().locator('#v').boundingBox();
    // object-fit: contain inside the element
    const ar = 1884 / 1046, w = Math.min(b.width, b.height * ar), h = w / ar;
    const x = b.x + (b.width - w) / 2, y = b.y + (b.height - h) / 2;
    return {x: x + CLIP_DIALOG.x * w, y: y + CLIP_DIALOG.y * h, width: CLIP_DIALOG.w * w, height: CLIP_DIALOG.h * h};
  };
  // On motion from the first frame (the edit dialog is already open): a slow
  // push toward it while the reorder point is typed and refused.
  const pushed = d.push(await clipRect(), {scale: 1.35, ms: 3000});
  await d.waitFor((t) => window.clipTime() >= t, CLIP_REFUSED, {timeout: 10000});
  await pushed;
  await n1;
  await d.hold('payoff: the legacy app refuses', 700);

  // The rule, in the app's source.
  await cut(async () => {
    await showMain(d, `${stage.base}/legacy-source`, () => !!document.querySelector('[data-mark="0"]'), {cover: false});
  });
  const n2 = d.say('n2', {wait: false});
  await d.sleep(400);
  await mark(0);
  await n2;

  // --- 2. One command: the desktop editor ---------------------------------------------
  await cut(async () => {
    await showMain(d, `${stage.base}/terminal`, () => typeof window.termSet === 'function', {cover: false});
  });
  const n3 = d.say('n3', {wait: false});
  const {command} = await stage.act('ui-command');
  await d.sleep(500);
  for (let i = 6; i <= command.length; i += 5) {
    await cf().evaluate((l) => window.termSet(l), [{t: 'cmd', s: command.slice(0, i)}]);
    await d.sleep(25);
  }
  await cf().evaluate((l) => window.termSet(l), [{t: 'cmd', s: command}]);
  const ui = await stage.act('start-ui');
  must(ui.command === command, 'the terminal shows the command that ran');
  await cf().evaluate((l) => window.termSet(l), [{t: 'cmd', s: ui.command}, {t: 'ok', s: `ready in ${secs(ui.readyMs)}`}]);
  must(ui.readyMs < 10000, `desktop UI ready in ${ui.readyMs} ms`);
  // Off camera, the editor opens at full width on the stock table, filtered to the film's row.
  await preloadSide(d, `${UI}/tblStock`, 0);
  const side = await waitSide(d, (f) => f.url().startsWith(UI));
  const sideRow = () => side.locator('tbody tr', {hasText: 'Cleveland'}).first();
  await openStock(side, item);
  const heads0 = await side.locator('thead th').allInnerTexts();
  const qtyCol = heads0.findIndex((h) => /Qty On Hand/.test(h));
  const reoCol = heads0.findIndex((h) => /Reorder Pt/.test(h));
  must(qtyCol > 0 && reoCol > 0, `the editor has Qty On Hand and Reorder Pt columns (${heads0.join('|')})`);
  const sideReo = () => sideRow().locator('td').nth(reoCol);
  must(Number((await sideReo().innerText()).trim()) === Number(reorder0), `editor shows reorder ${reorder0} for CLE/${item}`);
  await n3;
  // The host starts now, off camera: the web screen needs it two beats on.
  const hostP = stage.act('start-host');

  // The editor, full frame: the same row; the field the old app refused changes.
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.solo());
  });
  const n4 = d.say('n4', {wait: false});
  await d.frame([side.locator('thead th').first(), side.getByPlaceholder('Search...'), sideRow().locator('td').nth(reoCol)], {pad: 28, ms: 700, max: 1.5});
  await d.sleep(2600);
  await dblclick(d, sideReo());
  await sideReo().locator('input').waitFor({timeout: 5000});
  await d.page.keyboard.press('ControlOrMeta+A');
  await d.page.keyboard.type(String(REO1), {delay: 100});
  await d.page.keyboard.press('Enter');
  await d.sleep(150);
  await d.click(side.getByRole('button', {name: 'Save all'}), {after: 200});
  await side.getByRole('button', {name: 'Save all'}).waitFor({state: 'detached', timeout: 15000});
  await side.waitForFunction(([r, v, c]) => {
    const td = [...document.querySelectorAll('tbody tr')].find((tr) => tr.textContent.includes(r))?.querySelectorAll('td')[c];
    return td && td.textContent.trim() === String(v);
  }, ['Cleveland', REO1, reoCol], {timeout: 15000});
  await d.hideCursor();
  const [{r: reoSaved}] = await sqlRows(stage, `SELECT ReorderPt AS r FROM dbo.tblStock WHERE WhseCode='CLE' AND ItemNo='${item}'`);
  must(Number(reoSaved) === REO1, `SQL has reorder ${REO1} after the save (${reoSaved})`);
  await d.badge(`Saved: ${REO1}`, `Reorder Pt · CLE / ${item} · in SQL Server`, {tone: 'warn', mode: 'stamp', at: 'bottom', holdMs: 1800});
  await n4;
  await d.hold('payoff: the database never had the rule', 700);
  const host = await hostP;
  must(host.readyMs < 15000, `host ready in ${host.readyMs} ms`);

  // --- 3. A host you deploy; the rule as one metadata line ----------------------------
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.unsplit());
    await showMain(d, `${stage.base}/diagram`, () => typeof window.draw === 'function', {cover: false});
    await preloadSide(d, `${APP}/`, 0.45);
  });
  const n5 = d.say('n5', {wait: false});
  const draw = (n) => cf().evaluate((k) => window.draw(k), n);
  await draw(1); await d.sleep(250);
  await draw(2); await d.sleep(500);
  await draw(3); await d.sleep(700);
  await draw(4); await d.sleep(900);
  // The screen's data layer: the hook calls, line numbers real.
  await cut(async () => {
    await showMain(d, `${stage.base}/source`, () => !!document.querySelector('[data-mark="1"]'), {cover: false});
  });
  await mark(0); await d.sleep(900);
  await mark(1);
  const app = await waitSide(d, (f) => f.url().startsWith(APP));
  const heading = (re) => d.waitFor((s) => [...document.querySelectorAll('th')].some((t) => new RegExp(s).test(t.textContent)), re.source, {frame: app, timeout: 20000})
    .catch(async () => { throw new Error(`take: web screen has no ${re} heading (${app.url()}: ${(await app.locator('body').innerText().catch(() => '?')).slice(0, 300)})`); });
  await heading(/Reorder at/);
  let heads = await app.locator('th').allInnerTexts();
  must(heads.some((h) => h.includes('Reorder at') && !h.includes('🔒')), `before the rule, Reorder at is editable (${heads.join('|')})`);
  await n5;

  // The host's settings beside the web screen; the rule goes in on camera.
  const SETTINGS = `${stage.base}/settings`;
  await cut(async () => {
    await showMain(d, SETTINGS, () => !!document.querySelector('main .l'), {cover: false});
    await split(d, `${APP}/`, 0.55);
  });
  await heading(/Reorder at/);
  const n6 = d.say('n6', {wait: false});
  await d.sleep(500);
  const restarted = await stage.act('add-rule');
  must(restarted.readyMs < 15000, `host restarted in ${restarted.readyMs} ms`);
  // The file with the new line, run line empty until the line has typed in.
  await showMain(d, `${SETTINGS}?run=0`, () => !!document.querySelector('[data-mark="0"]'), {cover: false});
  await d.sleep(1500); // the new line types itself in
  await mark(0);
  await cf().evaluate((t) => window.setRun(t), restarted.line);
  await d.sleep(600);
  // The web screen reloads on the restarted host under a still (no blank pane).
  await cut(async () => {
    await app.goto(`${APP}/`);
    await heading(/Reorder at.*🔒/);
  });
  heads = await app.locator('th').allInnerTexts();
  must(heads.some((h) => h.includes('Reorder at') && h.includes('🔒')), `after the rule, Reorder at is locked for this caller (${heads.join('|')})`);
  await n6;
  await d.sleep(800); // the rule beside its lock
  // The lock, full frame and close.
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.solo());
  });
  const n7 = d.say('n7', {wait: false});
  const lockRow = app.locator(`tr[data-row="${item}"]`);
  const signedIn = app.getByTestId('signed-in');
  must(/Dana/.test(await signedIn.innerText()) && /warehouse/.test(await signedIn.innerText()), `the screen says it is signed in as Dana, warehouse (${await signedIn.innerText()})`);
  // Who is signed in, the locked heading and the row's value, in one close frame.
  await d.frame([signedIn, app.locator('th', {hasText: 'Reorder at'}), lockRow.locator('td').nth(5)], {pad: 36, ms: 700, max: 2.2});
  await n7;
  await d.hold('payoff: the lock', 1400);

  // Write the locked field through GraphQL anyway, full frame. The console's
  // SQL strip is a real read of the row, before and after each Run.
  const mq = `mutation {\n  tblStock(update: {\n    whseCode: "CLE", itemNo: "${item}"\n    reorderPt: ${REO2} })\n}`;
  const reoSql = `SELECT ReorderPt FROM dbo.tblStock WHERE WhseCode = 'CLE' AND ItemNo = '${item}'`;
  const check = {sql: reoSql, column: 'ReorderPt', label: 'SQL Server · ReorderPt'};
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.unsplit());
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await consoleSet({title: 'GraphQL', endpoint: 'POST localhost:5323/graphql', caller: {name: 'Dana', role: 'warehouse'},
      action: 'graphql-host', request: mq, hero: {path: 'errors.0.message'}, check});
  });
  must(Number(await cf().evaluate(() => window.consoleCheck)) === REO1, `the SQL strip reads ${REO1} before Dana's write`);
  await d.say('n8');
  await d.click(runBtn(), {after: 150});
  const n9 = d.say('n9', {wait: false});
  await runs(1);
  const probe = await cf().evaluate(() => window.consoleLast);
  must(probe.errors?.length && /not permitted by authorization policy/.test(probe.errors[0].message), `host refuses the reorderPt write by policy (${JSON.stringify(probe).slice(0, 240)})`);
  must(Number(await cf().evaluate(() => window.consoleCheck)) === REO1, `ReorderPt still ${REO1} in SQL after Dana's write`);
  await d.hideCursor();
  await n9;
  await d.sleep(500);
  // Sam in Purchasing: the identical request with his token goes through; SQL has it.
  await d.unfocus({ms: 300});
  await consoleSet({title: 'GraphQL', endpoint: 'POST localhost:5323/graphql', caller: {name: 'Sam', role: 'purchasing'},
    action: 'graphql-host-purchasing', request: mq, hero: {path: 'data.tblStock', label: 'rows updated'}, check});
  const n10b = d.say('n10b', {wait: false});
  await d.sleep(1100);
  await d.click(runBtn(), {after: 150});
  await runs(2);
  const ok2 = await cf().evaluate(() => window.consoleLast);
  must(!ok2.errors && Number(ok2.data?.tblStock) === 1, `Sam's write goes through, one row (${JSON.stringify(ok2).slice(0, 240)})`);
  must(Number(await cf().evaluate(() => window.consoleCheck)) === REO2, `SQL has ${REO2} after Sam's write`);
  await d.hideCursor();
  await n10b;
  await d.hold('payoff: the right person, the same write', 1400);

  // Before / after: the `if` from the dialog's source, then the host's line.
  await cut(async () => {
    await showMain(d, `${stage.base}/rule`, () => typeof window.reveal === 'function', {cover: false});
  });
  const n11 = d.say('n11', {wait: false});
  await d.sleep(1300);
  await cf().evaluate(() => window.reveal());
  await n11;
  await d.hold('payoff: the rule moved to the server', 1600);
  d.mark('tagline');
}

// The side frame, once it exists (and, with `ok`, once it shows the right app).
async function waitSide(d, ok = () => true) {
  for (let i = 0; i < 200; i++) {
    const f = sideFrame(d);
    if (f && ok(f)) return f;
    await d.sleep(100);
  }
  throw new Error('take: side frame never loaded');
}

// The editor's stock grid (the URL names the table), filtered to one item,
// sidebar closed. Off camera (raw Playwright events, not d.click).
async function openStock(side, item) {
  await side.locator('tbody tr', {hasText: 'Cleveland'}).first().waitFor({state: 'attached', timeout: 20000});
  const colPick = side.getByRole('banner').getByRole('combobox');
  await colPick.selectOption({label: 'Item No'}).catch(async () => {
    await colPick.dispatchEvent('click');
    await side.getByRole('option', {name: 'Item No', exact: true}).dispatchEvent('click');
  });
  await side.getByPlaceholder('Search...').fill(item);
  await side.getByPlaceholder('Search...').press('Enter');
  await side.getByText(/^Page 1 of 1$/).waitFor({state: 'attached', timeout: 15000});
  if (await side.getByRole('navigation', {name: 'Tables'}).isVisible()) await side.getByRole('button', {name: 'Toggle sidebar'}).dispatchEvent('click');
  await side.waitForTimeout(400);
}

// Run SQL through the stage (the console's own action) and return its rows.
async function sqlRows(stage, sql) {
  return (await stage.act('sql-rows', {sql})).rows;
}
