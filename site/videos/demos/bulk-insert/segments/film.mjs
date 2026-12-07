// bulk-insert: one continuous take on the stage's frame page.
//
//   1. The hook: tonight's meter readings loaded the row-at-a-time way, one
//      GraphQL insert request per reading, as the importer's token. The
//      console times the run and shows its rate; SQL counts the rows.
//   2. BifrostQL, defined by 5 s: the host's appsettings.json, where one
//      metadata line lets dbo.Reading take 5,000 rows in one batch and scopes
//      it to the caller's utility (tenant-filter, from the token), and another
//      stamps every row's LoadedOn on the server.
//   3. The next 5,000 readings as one reading_batch request, which sends no
//      UtilityId and no LoadedOn: the console times it beside the loop's rate,
//      SQL counts the rows, and the host's own log line names the set-based
//      path it took.
//   4. A batch with one unknown meter id: refused whole, the error names the
//      action, and SQL's count does not move.
//   5. SQL: every row tonight carries the token's utility and a server load
//      time.
//
// Everything on screen is real: the host starts during the take (its ready
// time is measured); each Run sends real requests to it and the rates are
// timed in the browser during this take, never typed in; the SQL strip is a
// real read after each Run; the log line is read from the host's log. The
// take throws when a claim does not hold.
import {stageClient, showMain} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const {loop: LOOP, batch: BATCH, night: NIGHT, utility: UTILITY} = st.db;
  const CONSOLE = `${stage.base}/console`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const runBtn = () => cf().getByRole('button', {name: /^Run/});
  const runs = async (n, timeout = 60000) => cf().waitForFunction((k) => window.consoleRuns === k, n, {timeout});
  const consoleSet = (c) => cf().evaluate((x) => window.consoleSet(x), c);
  const tonight = {sql: `SELECT COUNT(*) AS n FROM dbo.Reading WHERE ReadAt >= '${NIGHT}'`, column: 'n', label: `SQL Server · readings since ${NIGHT}`};
  const measured = () => cf().evaluate(() => window.consoleMeasured);
  const fmt = (n) => Number(n).toLocaleString('en-US');
  const {claims} = await stage.act('claims');
  const caller = {name: 'importer', role: `utility ${claims.utility}`, claims, keys: ['sub', 'utility'], key: 'utility'};

  // --- 1. The hook: one request per reading -----------------------------------------------
  // The host starts behind the opening (its measured ready time is shown with
  // its settings), so the loop waits for it. Recording starts before this
  // script does, so the first frame moves.
  const hostP = stage.act('start-host');
  await cf().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  await cf().evaluate((x) => { const p = window.consoleSet(x); window.consoleReveal(); return p; },
    {title: 'GraphQL', endpoint: `× ${LOOP} readings, one request each`, caller, action: 'loop-insert',
      request: st.db.single, measure: {rows: 'inserted', label: 'one request per reading', slow: true}, check: tonight});
  // The camera keeps moving while the host comes up: in on the request, then
  // a slow pull back to the whole console, with Run pressed (no cursor trip)
  // as soon as the host answers.
  const n1 = d.say('n1', {wait: false});
  await d.frame([cf().locator('#reqText')], {pad: 40, ms: 1600, max: 1.5});
  const back = d.frame([cf().locator('#reqText'), cf().getByTestId('check')], {pad: 30, ms: 3200, max: 1.2});
  const host = await hostP;
  must(host.readyMs < 15000, `host ready in ${host.readyMs} ms`);
  await cf().evaluate(() => document.getElementById('run').click());
  await back;
  await runs(1);
  const loop = await measured();
  const loopAnswer = await cf().evaluate(() => window.consoleLast);
  must(!loopAnswer.errors && loopAnswer.inserted === LOOP, `the loop inserts ${LOOP} readings (${JSON.stringify(loopAnswer).slice(0, 240)})`);
  must(Number(await cf().evaluate(() => window.consoleCheck)) === LOOP, `SQL counts ${LOOP} readings tonight`);
  console.log(`[take] loop: ${loop.rows} rows in ${loop.ms} ms = ${loop.rate} rows/s`);
  await n1;

  // --- 2. BifrostQL: the metadata -----------------------------------------------------------
  await cut(async () => {
    await showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark="1"]'), {cover: false});
  });
  const n2 = d.say('n2', {wait: false});
  await d.badge('BifrostQL', 'open source · .NET · your database as a GraphQL API', {tone: 'info', mode: 'stamp', at: 'bottom', holdMs: 2000, sfx: false});
  await d.frame([cf().locator('[data-mark="0"]'), cf().locator('[data-mark="1"]')], {pad: 60, ms: 900, max: 1.5});
  await mark(0);
  await n2;
  await mark(1);
  await d.say('n2b');

  // --- 3. The next 5,000 readings, one request -------------------------------------------
  await cut(async () => {
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await consoleSet({title: 'GraphQL', endpoint: 'one request', caller, action: 'batch-insert',
      request: st.db.batchShown, measure: {rows: 'data.reading_batch', label: 'one batch', vs: loop.rate}, check: tonight, compact: true,
      prior: {label: 'one request per reading', value: `${fmt(loop.rate)} rows/s`, bad: true}});
  });
  const n3 = d.say('n3', {wait: false});
  await d.sleep(1200);
  await d.click(runBtn(), {after: 150});
  await runs(1);
  await d.hideCursor();
  const batch = await measured();
  const batchAnswer = await cf().evaluate(() => window.consoleLast);
  must(!batchAnswer.errors && Number(batchAnswer.data?.reading_batch) === BATCH, `the batch writes ${BATCH} rows (${JSON.stringify(batchAnswer).slice(0, 240)})`);
  must(Number(await cf().evaluate(() => window.consoleCheck)) === LOOP + BATCH, `SQL counts ${LOOP + BATCH} readings tonight`);
  console.log(`[take] batch: ${batch.rows} rows in ${batch.ms} ms = ${batch.rate} rows/s (${(batch.rate / loop.rate).toFixed(1)}x)`);
  must(batch.rate > loop.rate * 5, `the batch is much faster than the loop (${batch.rate} vs ${loop.rate})`);
  const {lines} = await stage.act('bulk-log');
  const streamed = lines.find((l) => new RegExp(`streamed ${BATCH} rows into staging`).test(l));
  must(streamed, `the host log shows the set-based path (${lines.join(' | ').slice(0, 300)})`);
  console.log('[take] host log:', streamed.trim());
  // The host's own log line for this batch, as written.
  await cf().evaluate((t) => window.consoleNote('host log', t), streamed.trim().replace(/^.*?(Bulk batch)/, '$1'));
  d.mark('payoff-rate');
  await n3;
  await d.hold('payoff: the batch rate beside the loop\'s', 600);

  // --- 4. One bad row, and none land --------------------------------------------------------
  await d.unfocus({ms: 300});
  await consoleSet({title: 'GraphQL', endpoint: 'one request', caller, action: 'bad-batch',
    request: st.db.badShown, hero: {path: 'errors.0.extensions.actionIndex', label: 'refused · the error names action'}, compact: true,
    check: {...tonight, label: `SQL Server · readings since ${NIGHT} · unchanged`},
    prior: {label: `one batch · ${fmt(BATCH)} rows`, value: `${fmt(batch.rate)} rows/s`}});
  const n4 = d.say('n4', {wait: false});
  await d.sleep(500);
  await d.click(runBtn(), {after: 150});
  await runs(2);
  await d.hideCursor();
  const bad = await cf().evaluate(() => window.consoleLast);
  must(bad.errors?.length && bad.errors[0].extensions?.actionIndex === st.db.badIndex,
    `the bad batch is refused at action ${st.db.badIndex} (${JSON.stringify(bad).slice(0, 300)})`);
  must(Number(await cf().evaluate(() => window.consoleCheck)) === LOOP + BATCH, `SQL still counts ${LOOP + BATCH}: none of the bad batch landed`);
  console.log('[take] bad batch:', JSON.stringify(bad.errors[0]).slice(0, 300));
  await n4;
  await d.hold('payoff: nothing landed', 400);

  // --- 5. Every row through the rules ---------------------------------------------------
  const stamped = `SELECT FORMAT(COUNT(*), 'N0') AS rows_tonight,\n  FORMAT(SUM(CASE WHEN UtilityId = ${UTILITY} THEN 1 ELSE 0 END), 'N0') AS utility_from_token,\n  FORMAT(COUNT(LoadedOn), 'N0') AS loaded_on_set_by_server\nFROM dbo.Reading WHERE ReadAt >= '${NIGHT}'`;
  await d.unfocus({ms: 300});
  await consoleSet({title: 'SQL Server · Gridwise', endpoint: 'tonight\'s readings', action: 'sql-rows', request: stamped,
    hero: {column: 'loaded_on_set_by_server', label: 'rows stamped by the server'}});
  const n5 = d.say('n5', {wait: false});
  await d.sleep(900);
  await d.click(runBtn(), {after: 150});
  await runs(3);
  await d.hideCursor();
  const [row] = (await cf().evaluate(() => window.consoleLast)).rows;
  must([row.rows_tonight, row.utility_from_token, row.loaded_on_set_by_server].every((v) => Number(String(v).replace(/,/g, '')) === LOOP + BATCH), `every row tonight is stamped (${JSON.stringify(row)})`);
  await d.frame([cf().locator('#reqText'), cf().locator('#res table')], {pad: 30, ms: 700, max: 1.3});
  await n5;
  await d.hold('payoff: every row stamped', 1200);
  d.mark('tagline');
}
