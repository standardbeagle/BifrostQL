// resp: one continuous take on the stage's frame page.
//
//   1. The hook: a RESP client (the console speaks RESP over TLS with the
//      stage's own client) asks for a product's name and price by key, as the
//      Larder & Co storefront. No Redis runs anywhere: the row comes from SQL
//      Server, and the SQL strip reads the same price. BifrostQL is named.
//   2. The price changes in SQL (a SQL console beside it), and the very next
//      HGET has the new price: there is no cache to invalidate.
//   3. Program.cs: the one call that adds the Redis protocol, its TLS option
//      and the login store, each marked as it is named.
//   4. BENCH pipelined GETs over four connections, timed in the browser in
//      this take, every one a row.
//   5. The other shop's login sends the same HGET and gets (nil); beside it,
//      the one tenant rule, from the host's appsettings.json, that hides it.
//
// Everything on screen is real: each Run sends real RESP commands over TLS
// to the host's loopback listener; the rate is timed in this take; the SQL
// strip is a real read after each Run. The take throws when a claim does not
// hold.
import {stageClient, showMain, split, sideFrame} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const {key: KEY, bench: BENCH, conns: CONNS, port: PORT, logins: [LARDER, BRIGHT]} = st.db;
  const CONSOLE = `${stage.base}/console`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const runBtn = (f = cf()) => f.getByRole('button', {name: /^Run/});
  const runs = async (n, f = cf(), timeout = 60000) => f.waitForFunction((k) => window.consoleRuns === k, n, {timeout});
  const set = (c, f = cf()) => f.evaluate((x) => window.consoleSet(x), c);
  // Run once and wait for that run: consoleRuns counts every Run since the page loaded, and a
  // page shown again without a reload keeps counting.
  const runOnce = async (f = cf()) => {
    const n = await f.evaluate(() => window.consoleRuns);
    await d.click(runBtn(f), {after: 150});
    await runs(n + 1, f);
  };
  const last = (f = cf()) => f.evaluate(() => window.consoleLast);
  const fmt = (n) => Number(n).toLocaleString('en-US');
  const price = {sql: `SELECT Price FROM dbo.Product WHERE ProductId = ${KEY}`, column: 'Price', label: `SQL Server · product ${KEY} · Price`};
  const endpoint = `RESP · 127.0.0.1:${PORT} · TLS`;
  const as = (l) => ({name: l.user, role: l.shop});
  const getReq = `HGET product:${KEY} Name\nHGET product:${KEY} Price`;
  const priceReq = `HGET product:${KEY} Price`;
  // The console is a RESP client in the stage (real RESP over TLS), not redis-cli: it says so.
  const CLIENT = 'RESP client';
  const short = 'RESP · TLS';

  // --- 1. The hook: a Redis HGET answered by SQL Server ----------------------------------
  // Recording starts before this script does, so the first frame moves; Run
  // is pressed at once (no cursor trip).
  await cf().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  await cf().evaluate((x) => { const p = window.consoleSet(x); window.consoleReveal(); return p; },
    {title: CLIENT, endpoint, caller: as(LARDER), action: `resp-${LARDER.user}`, text: true, request: getReq,
      hero: {path: 'replies.1', label: 'HGET · Price'}, check: price});
  const n1 = d.say('n1', {wait: false});
  await cf().evaluate(() => document.getElementById('run').click());
  await d.frame([cf().locator('#reqText')], {pad: 40, ms: 1400, max: 1.5});
  await runs(1);
  await d.frame([cf().locator('#res pre'), cf().getByTestId('hero'), cf().getByTestId('check')], {pad: 30, ms: 1600, max: 1.25});
  const first = await last();
  must(typeof first.replies[0] === 'string' && first.replies[0].length > 0
    && String(first.replies[1]) === String(await cf().evaluate(() => window.consoleCheck)),
    `HGET returns SQL's row (${JSON.stringify(first).slice(0, 240)})`);
  await n1;

  // --- 2. A price change in SQL, and the next HGET ----------------------------------------
  const newPrice = (Number(first.replies[1]) + 0.5).toFixed(2);
  await cut(async () => {
    await set({title: CLIENT, endpoint: short, caller: as(LARDER), action: `resp-${LARDER.user}`, text: true, request: priceReq,
      hero: {path: 'replies.0', label: 'HGET · Price'}, prior: {label: 'before', value: String(first.replies[1])}});
    await split(d, `${stage.base}/sql`, 0.5);
    const side = await waitSide(d, (f) => f.url().includes('/sql'));
    await side.waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 20000});
    await set({title: 'SQL Server · Pantry', endpoint: 'the storefront\'s database', action: 'sql-update',
      request: `UPDATE dbo.Product\n   SET Price = ${newPrice}\n WHERE ProductId = ${KEY}`, hero: {column: 'Price', label: 'Price in SQL'}}, side);
  });
  const n2 = d.say('n2', {wait: false});
  await d.sleep(700);
  await runOnce(sideFrame(d));
  await d.sleep(400);
  await runOnce();
  await d.hideCursor();
  const after = await last();
  must(String(after.replies[0]) === newPrice, `the next HGET has the new price (${after.replies[0]} vs ${newPrice})`);
  await n2;
  await d.hold('payoff: no cache to invalidate', 500);

  // --- 3. BifrostQL: the one call that adds the Redis protocol ----------------------------
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.unsplit());
    await showMain(d, `${stage.base}/program`, () => !!document.querySelector('[data-mark="2"]'), {cover: false});
  });
  const n3 = d.say('n3', {wait: false});
  await d.frame([cf().locator('[data-mark="0"]'), cf().locator('[data-mark="2"]')], {pad: 50, ms: 900, max: 1.3});
  // Each mark lands on the words that name it (cue times from the line's start).
  await mark(0); await d.sleep(2200); await mark(1); await d.sleep(900); await mark(2);
  await n3;

  // --- 4. The bench -----------------------------------------------------------------------
  await cut(async () => {
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await set({title: CLIENT, endpoint: `${endpoint} · ${CONNS} connections, pipelined`, caller: as(LARDER), action: 'resp-bench', text: true,
      request: `# ${fmt(BENCH)} GETs of Larder & Co's products, ${fmt(BENCH / CONNS)} per connection,\n# sent 1,000 at a time\nGET product:<id>  × ${fmt(BENCH)}`,
      measure: {rows: 'rows', label: `pipelined · ${CONNS} connections`, unit: 'GETs'}});
  });
  const n4 = d.say('n4', {wait: false});
  await d.sleep(500);
  {
    // If the bench outlasts its line, the console's clock ticks and each wait
    // is marked as a deliberate hold on that clock.
    const n = await cf().evaluate(() => window.consoleRuns);
    await d.click(runBtn(), {after: 150});
    await d.hideCursor();
    for (let t = 0; await cf().evaluate((k) => window.consoleRuns <= k, n); t += 300) {
      if (t > 120000) throw new Error('take: the bench never finished');
      await d.hold('the bench runs; its clock ticks', 300);
    }
  }
  const b = await last();
  const m = await cf().evaluate(() => window.consoleMeasured);
  must(b.rows === BENCH && b.nil === 0 && b.err === 0, `every GET returns a row (${JSON.stringify(b).slice(0, 200)})`);
  console.log(`[take] bench: ${m.rows} GETs in ${m.ms} ms = ${m.rate} GETs/s`);
  await d.frame([cf().locator('#res pre'), cf().getByTestId('hero')], {pad: 30, ms: 800, max: 1.3});
  await n4;
  await d.hold('payoff: the measured rate', 1500);

  // --- 5. The other shop's login, and the rule that hides the row ------------------------
  await cut(async () => {
    await d.unfocus({ms: 0});
    await set({title: CLIENT, endpoint: short, caller: as(BRIGHT), action: `resp-${BRIGHT.user}`, text: true, request: priceReq,
      hero: {path: 'cli.0', label: `as ${BRIGHT.user}`},
      prior: {label: `as ${LARDER.user}`, value: newPrice},
      check: {sql: `SELECT s.Name AS shop FROM dbo.Product p JOIN dbo.Shop s ON s.ShopId = p.ShopId WHERE p.ProductId = ${KEY}`, column: 'shop', label: `in SQL, product ${KEY} is`}});
    await split(d, `${stage.base}/rule`, 0.5);
    await waitSide(d, (f) => f.url().includes('/rule'));
  });
  const n5 = d.say('n5', {wait: false});
  await d.sleep(600);
  await runOnce();
  await d.hideCursor();
  const other = await last();
  must(other.replies[0] === null && other.cli[0] === '(nil)', `the other shop sees nothing (${JSON.stringify(other.replies)})`);
  must(await cf().evaluate(() => window.consoleCheck) === LARDER.shop, `SQL says the row is ${LARDER.shop}'s`);
  await n5;
  await d.hold('payoff: nil, and the rule that did it', 1200);
  d.mark('tagline');
}

async function waitSide(d, ok = () => true) {
  for (let i = 0; i < 200; i++) {
    const f = sideFrame(d);
    if (f && ok(f)) return f;
    await d.sleep(100);
  }
  throw new Error('take: side frame never loaded');
}
