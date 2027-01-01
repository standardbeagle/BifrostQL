// prometheus-metrics: one continuous take on the stage's frame page.
//
//   1. Tuesday: the servers are up, and Prometheus knows nothing of orders.
//   2. SQL Server's orders table, and the exporter that usually sits between.
//   3. BifrostQL's settings: one metadata block on dbo.orders.
//   4. curl on /metrics: 401, then the numbers.
//   5. The real Prometheus: its config and the target.
//   6. The total in Prometheus, with SQL Server's own sum on the same screen.
//   7. By region: two counts, two lines.
//   8. The dollar graph, flat; a new order in SQL Server; the same graph, one step up.
//   9. The login every scrape runs as, then the graph again.
//
// Prometheus, curl and every number are live; the take stops when an answer
// is not the one the narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  trouble: [[4900, 'orders'], [7400, 'chain']], columns: [[1200, 'region', 'status', 'total']], exporter: 3000,
  config: [[1500, 'db'], [3900, 'table', 'metric-name'], [5300, 'metric-count'], [6400, 'metric-sum'], [7700, 'metric-labels']],
  curl: [1500, 5600, 7300, 9300], targets: 1700, sql: [2400, 4200], lines: 2400, order: [2200, 5000], graph: 6000, step: 7800,
  step2: 2000, orders: 2300, closer: 4600,
};
const SUM = 'sum(shop_orders_sum)', BY_REGION = 'sum by (region) (shop_orders)';

// Prometheus in its own dark theme and a text size a small player can read
// (its pages scale with the root font size, as a browser's font setting does).
const dress = (port) => {
  if (location.port !== port) return;
  localStorage.setItem('mantine-color-scheme-value', 'dark');
  addEventListener('DOMContentLoaded', () => { document.documentElement.style.fontSize = /g0\.tab=graph/.test(location.search) ? '20px' : '25px'; });
};

export default async function run(d) {
  const stage = stageClient(d);
  const {prometheus} = await stage.state();
  await d.page.context().addInitScript(dress, new URL(prometheus).port);
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.clearLabels();
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (url, ready) => showMain(d, url, ready, {cover: false});
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const reveal = (...ids) => cf().evaluate((xs) => window.reveal(...xs), ids);
  const terminal = (p = '/terminal') => show(at(p), () => typeof window.term === 'function');
  // Resolves as the lines are up; a typed command goes on typing.
  const term = (lines, marks = [], bad = false) => cf().evaluate(([l, m, b]) => { window.term(l, m, b); }, [lines, marks, bad]);
  const values = async (expr) => (await stage.act('query', {expr})).rows;
  // The helpers below take the frame Prometheus is in: the stage's own, or the one beside sqlcmd.
  const editor = (p) => p.locator('.cm-content').first();
  // Prometheus' query box takes a key at a time; faster than this it drops some.
  const ask = async (p, expr) => {
    await d.click(editor(p), {ms: 350, after: 60});
    for (const [i, key] of [...expr].entries()) {
      // On a busy machine Prometheus redraws the box while it is typed in, and the caret jumps to the start: put it back.
      await editor(p).evaluate((box, n) => {
        const sel = box.ownerDocument.getSelection();
        const walk = box.ownerDocument.createTreeWalker(box, NodeFilter.SHOW_TEXT);
        for (let left = n, t; n && (t = walk.nextNode()); left -= t.length) {
          if (left > t.length) continue;
          if (sel.focusNode !== t || sel.focusOffset !== left) { box.focus({preventScroll: true}); sel.collapse(t, left); }
          return;
        }
      }, i);
      await d.page.keyboard.type(key);
      await d.sleep(36);
    }
    const typed = (await editor(p).innerText()).trim();
    must(typed === expr, `the query box holds ${expr} (it has ${typed})`);
  };
  // Prometheus' own result table holds exactly these rows.
  const answers = async (p, want) => {
    for (let i = 0; ; i++) {
      const seen = (await p.locator('table tbody tr').allInnerTexts()).map((t) => t.replace(/\s+/g, ' ').trim());
      if (String(seen) === String(want)) return;
      must(i < 60, `Prometheus answers ${want} (it shows ${seen})`);
      await d.sleep(100);
    }
  };

  // --- 1. Tuesday -------------------------------------------------------------------------------------
  await cf().waitForFunction(() => !!document.getElementById('chain'), null, {timeout: 20000});
  const servers = await cf().locator('#up p').allInnerTexts();
  must(servers.length === 2 && servers.every((s) => /\s1$/.test(s)), `every server is up (${servers})`);
  must(/no data/.test(await cf().locator('#orders').innerText()), 'Prometheus has no series named orders');
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 0, width: 800, height: 400}, ms: 3800, scale: 1}); // open on motion, out to the whole page
  await reveal('up');
  await d.sleep(450);
  d.mark('open');
  const n1 = beat('n1');
  for (const [ms, id] of CUES.trouble) { await n1.at(ms); await reveal(id); }
  await d.sleep(450);
  d.mark('n1-chain');
  await n1.said;

  // --- 2. The table ---------------------------------------------------------------------------------
  await cut(() => show(at('/orders'), () => typeof window.col === 'function'));
  const n2 = beat('n2');
  for (const [ms, ...cols] of CUES.columns) { await n2.at(ms); await cf().evaluate((c) => window.col(...c), cols); }
  await n2.at(CUES.exporter);
  await reveal('exporter');
  await d.sleep(450);
  d.mark('n2-exporter');
  await n2.said;

  // --- 3. The settings ------------------------------------------------------------------------------
  await cut(() => show(at('/config'), () => typeof window.part === 'function'));
  const n3 = beat('n3');
  for (const [ms, ...parts] of CUES.config) { await n3.at(ms); await cf().evaluate((p) => window.part(...p), parts); }
  await d.sleep(400);
  d.mark('n3-labels');
  await n3.said;

  // --- 4. curl --------------------------------------------------------------------------------------
  await cut(() => terminal());
  const n4 = beat('n4');
  const bare = await stage.act('curl-bare');
  must(/^HTTP\/1\.1 401 /.test(bare.out) && !/shop_orders/.test(bare.out), `no secret is 401 (${bare.out})`);
  const full = await stage.act('curl-secret');
  const lines = full.out.split('\n');
  must(lines.length === 8 && lines.filter((l) => l.startsWith('shop_orders{')).length === 4 && lines.filter((l) => l.startsWith('shop_orders_sum{')).length === 4,
    `both metrics come back, four series each (${full.out})`);
  await n4.at(CUES.curl[0]);
  await term([{cmd: bare.cmd, typed: true}]);
  await n4.at(CUES.curl[1]);
  await term([{cmd: bare.cmd}, {out: bare.out}], ['401 Unauthorized'], true);
  d.mark('n4-401');
  await n4.at(CUES.curl[2]);
  await term([{cmd: full.cmd}, {out: full.out}], ['shop_orders{']);
  d.mark('n4-counts');
  await n4.at(CUES.curl[3]);
  await term([{cmd: full.cmd}, {out: full.out}], ['shop_orders_sum{']);
  d.mark('n4-dollars');
  await n4.said;
  await d.hold('payoff: the numbers', 500);

  // --- 5. Prometheus: config, target, queries ----------------------------------------------------------
  await cut(() => show(`${prometheus}/config`, () => /credentials_file/.test(document.body.innerText)));
  const secretLine = cf().getByText('credentials_file', {exact: false}).last();
  await secretLine.evaluate((e) => e.scrollIntoView({block: 'center'}));
  const n5 = beat('n5');
  await d.focus(secretLine, {scale: 1.5, ms: 700});
  await d.label(secretLine, 'the token', {tone: 'good', only: true});
  d.mark('n5-config');
  await n5.at(CUES.targets);
  await cut(() => show(`${prometheus}/targets?pool=shop`, () => /\bUP\b/i.test(document.body.innerText) && /shop/.test(document.body.innerText)));
  must((await values('up{job="shop"}'))[0]?.value === '1', 'the shop target is up');
  d.mark('n5-target');
  await n5.said;
  await d.sleep(500);

  // --- 6. The total, twice on one screen -----------------------------------------------------------------
  const prom = cf().frameLocator('#prom');
  await cut(async () => { await show(at('/beside'), () => typeof window.term === 'function'); await editor(prom).waitFor({timeout: 15000});
  });
  const n6 = beat('n6');
  const sum = await stage.act('sum');
  must(Number(sum.out) === 852, `SQL Server's own sum is 852 too (${sum.out})`);
  const sqlcmd = (async () => {
    await n6.at(CUES.sql[0]);
    await term([{cmd: sum.cmd, prompt: '1>', typed: true}]);
    await n6.at(CUES.sql[1]);
    await term([{cmd: sum.cmd, prompt: '1>'}, {out: sum.out}], [sum.out]);
  })();
  await Promise.all([sqlcmd, (async () => {
    await ask(prom, SUM);
    await d.click(prom.getByRole('button', {name: 'Execute'}));
    await answers(prom, ['{} 852']);
  })()]);
  await d.label(prom.locator('table tbody tr td').last(), '852', {tone: 'good', only: true}); // Prometheus prints it small, at the far edge
  await d.sleep(300);
  d.mark('n6-both');
  await n6.said;
  await d.hold('payoff: the same sum', 500);

  // --- 7. By region ---------------------------------------------------------------------------------------
  const query = (expr, tab) => `${prometheus}/query?g0.expr=${encodeURIComponent(expr)}&g0.show_tree=0&g0.tab=${tab}&g0.range_input=1m&g0.res_type=auto&g0.res_density=medium&g0.display_mode=lines&g0.show_exemplars=0`;
  const openGraph = (expr) => cut(async () => {
    await d.hideCursor();
    await show(query(expr, 'graph'), () => !!document.querySelector('.u-over'));
    await cf().locator('.uplot').first().evaluate((e) => { e.scrollIntoView({block: 'center'}); document.scrollingElement.scrollBy(0, -18); }); // the top line clear of Prometheus' own bar
    await d.sleep(300);
  });
  await cut(async () => {
    await d.hideCursor();
    await show(query(BY_REGION, 'table'), () => !!document.querySelector('table tbody tr'));
    await answers(cf(), ['{region="east"} 2', '{region="west"} 3']);
  });
  const n7 = beat('n7');
  d.mark('n7-regions');
  await n7.at(CUES.lines);
  await openGraph(BY_REGION);
  const legend = await cf().locator('body').innerText();
  must(/region="east"/.test(legend) && /region="west"/.test(legend), 'the graph has a line for each region');
  d.mark('n7-lines');
  await n7.said;
  await d.hold('payoff: by region', 400);

  // --- 8. A new order, one step up -------------------------------------------------------------------------
  // Enter in the query box runs it again; the box is above the picture, so nothing scrolls.
  const again = async () => {
    await cf().evaluate(() => document.querySelector('.cm-content').focus({preventScroll: true}));
    await d.page.keyboard.press('Enter');
    await d.sleep(500);
  };
  // Points at the line, its newest end unless told otherwise: Prometheus' own tooltip reads this value.
  const newest = async (value, x = 0.985, timeout = 5000) => {
    const b = await d.box(cf().locator('.u-over').first());
    await d.moveTo(b.x + b.width * x, b.y + b.height * 0.3, {ms: 500});
    await cf().locator('.u-tooltip', {hasText: value}).waitFor({state: 'visible', timeout});
  };
  await openGraph(SUM);
  await newest('852');
  d.mark('n8-flat');
  const n8 = beat('n8');
  const insert = "INSERT INTO orders (customer_id, region, status, total)\n   VALUES (3, 'east', 'open', 100.00);";
  await n8.at(CUES.order[0]);
  await cut(async () => { await d.hideCursor(); await terminal('/sql'); });
  await term([{cmd: insert, prompt: '1>', typed: true}]);
  const ordered = stage.act('new-order');
  await n8.at(CUES.order[1]);
  const done = await ordered;
  must(done.insert === insert && /1 rows? affected/.test(done.inserted), `SQL Server took the order (${JSON.stringify(done)})`);
  await term([{cmd: insert, prompt: '1>'}, {out: done.inserted}], ['1 rows affected']);
  d.mark('n8-insert');
  await n8.at(CUES.graph);
  await openGraph(SUM);
  const t0 = Date.now();
  while ((await values(SUM))[0]?.value !== '952') { must(Date.now() - t0 < 12000, 'Prometheus reaches 952 within the cache and scrape interval'); await d.sleep(200); }
  await n8.at(CUES.step);
  // The pointer reads the graph a few seconds before its right edge, so run the query again until the step is that far in.
  for (let i = 0; ; i++) {
    await again();
    try { await newest('952', 0.985, 1500); break; } catch (e) { must(i < 6, `the graph shows 952 near its newest end (${e.message})`); }
  }
  d.mark('n8-952');
  await n8.said;
  await d.hold('payoff: the step', 700);

  // --- 9. One step a scrape ---------------------------------------------------------
  const n9 = beat('n9');
  await n9.at(CUES.step2);
  await again();
  await d.focus(cf().locator('.uplot').first(), {scale: 1.25, ms: 900});
  d.mark('n9-step');
  await n9.said;
  await d.sleep(300);

  // --- 10. Tuesday's board, asked again -------------------------------------------------------------------
  await cut(async () => { await d.hideCursor(); await show(at('/today'), () => !!document.getElementById('orders')); await reveal('up'); });
  must(/\b6$/.test((await cf().locator('#orders').innerText()).trim()), 'Prometheus has the six orders');
  const n10 = beat('n10');
  await n10.at(CUES.orders);
  await reveal('orders');
  d.mark('n10-orders');
  await n10.at(CUES.closer);
  d.push(cf().locator('#orders'), {from: {x: 0, y: 0, width: 1280, height: 720}, scale: 1.25, ms: 4000});
  await n10.said;
  await d.sleep(500);

  d.mark('tagline');
}
