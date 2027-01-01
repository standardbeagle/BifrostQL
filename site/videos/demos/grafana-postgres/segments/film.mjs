// grafana-postgres: one continuous take on the stage's frame page.
//
//   1. Grafana on SQL Server itself: a total over both regions, and the query behind it.
//   2. SQL Server's orders table, two regions in it.
//   3. BifrostQL's settings: the rule, then each login's region and the Postgres port.
//   4. The real Grafana: its PostgreSQL data source, tested on camera.
//   5. The same panel query on the port; the port's limit (no GROUP BY) and the view that does the grouping.
//   6. The dashboard as west, then as east.
//   7. A new order in SQL Server, and both dashboards after a refresh.
//
// Grafana, psql and every number are live; the take stops when an answer is
// not the one the narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  typed: 8300, regions: [700, 1900], config: [[250, 0], [3300, 1]], port: 4200,
  source: [500, 3100], query: 1200, refusal: 3300, view: 5500, viewRule: 7000, switch: 200, inserted: 1900, refresh: 3000, east: 6300,
};

export default async function run(d) {
  const stage = stageClient(d);
  const {grafana, pg} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (url, ready) => showMain(d, url, ready, {cover: false});
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const light = (...marks) => cf().evaluate((ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(Number(l.dataset.mark ?? -1)))), marks);
  const panel = (title) => cf().locator(`section[data-testid="data-testid Panel header ${title}"]`);
  // The dashboard shows `total` and exactly these orders.
  const shows = async (total, ids) => {
    await panel('Sales').getByText(total, {exact: true}).first().waitFor({timeout: 15000});
    for (let i = 0; ; i++) {
      const seen = (await panel('Orders').innerText()).split(/\s+/);
      const has = [1, 2, 3, 4, 5, 6].filter((id) => seen.includes(String(id)));
      if (String(has) === String(ids)) return;
      must(i < 40, `the dashboard lists orders ${ids} (it has ${has})`);
      await d.sleep(200);
    }
  };
  const drawn = () => /Orders over time/.test(document.body.innerText) && /customer/.test(document.body.innerText) && /\$\d/.test(document.body.innerText);
  const hasSource = () => /Host URL/i.test(document.body.innerText);
  const hasQuery = () => /SELECT\s+total\s+FROM\s+orders/.test(document.body.innerText);
  const pick = async (from, to) => { // the dashboard's own drop-down
    await d.click(cf().getByText(from, {exact: true}).first());
    await d.click(cf().getByRole('option', {name: to}).first());
  };
  const config = () => show(at('/config'), () => !!document.querySelector('[data-mark="2"]'));
  const term = (...lines) => cf().evaluate((ls) => window.termSet(ls), lines);

  // --- 1. Grafana without BifrostQL ------------------------------------------------------------------
  // Each Grafana page once before the film opens, so that on camera it comes from the browser's cache.
  for (const [url, ready] of [[grafana.directEditor, hasQuery], [grafana.dataSource, hasSource], [grafana.editor, hasQuery], [grafana.dashboard, drawn]]) {
    // A cold Grafana on a busy runner now and then never draws its query editor; one reload does.
    try { await show(url, ready); } catch (e) { console.log(`  reloading once: ${e.message.slice(0, 120)}`); await showMain(d, url, ready, {cover: false, reload: true, timeout: 60000}); }
  }
  await show(grafana.direct, drawn);
  await shows('$852.00', [1, 2, 3, 4, 5]);
  await d.stage();
  await d.hideCursor();
  d.mark('open');
  const n1 = beat('n1');
  d.push(panel('Sales'), {scale: 1.5, ms: 3000}); // open on motion, in on the total
  await n1.at(CUES.typed);
  await cut(() => show(grafana.directEditor, hasQuery));
  await d.focus(cf().locator('.monaco-editor').first(), {scale: 1.6, ms: 900});
  await n1.said;

  // --- 2. The table behind them ---------------------------------------------------------------------
  await cut(() => show(at('/orders'), () => typeof window.lit === 'function'));
  const n2 = beat('n2');
  await n2.at(CUES.regions[0]);
  await cf().evaluate(() => window.lit('west'));
  await n2.at(CUES.regions[1]);
  await cf().evaluate(() => window.lit('east'));
  await n2.said;

  // --- 3. The settings ------------------------------------------------------------------------------
  await cut(config);
  const n3 = beat('n3');
  for (const [ms, ...marks] of CUES.config) { await n3.at(ms); await light(...marks); }
  await n3.said;
  await cut(async () => { await show(at('/logins'), () => !!document.querySelector('[data-mark="1"]')); await light(1); });
  const n4 = beat('n4');
  await n4.at(CUES.port);
  await light(0);
  await n4.said;

  // --- 4. Grafana's data source, and its own test -----------------------------------------------------
  await cut(() => show(grafana.dataSource, hasSource));
  const host = cf().getByRole('textbox', {name: /host url/i}).first();
  must(await host.inputValue() === pg, "the data source's host is the Postgres port");
  const n5 = beat('n5');
  await n5.at(CUES.source[0]);
  await d.focus(host, {scale: 1.5, ms: 900});
  await n5.at(CUES.source[1]);
  const user = cf().getByRole('textbox', {name: /username/i}).first();
  must(await user.inputValue() === 'west', 'the data source signs in as west');
  await user.evaluate((e) => e.scrollIntoView({block: 'center', behavior: 'smooth'}));
  await d.sleep(450);
  await d.focus(user, {scale: 1.5, ms: 700});
  await n5.said;
  const n6 = beat('n6');
  const test = cf().getByRole('button', {name: /save & test/i});
  await test.evaluate((b) => b.scrollIntoView({block: 'center', behavior: 'smooth'}));
  await d.sleep(450);
  await d.focus(test, {scale: 1.5, ms: 500});
  await d.click(test);
  const ok = cf().getByText('Database Connection OK').first();
  await ok.waitFor({timeout: 15000});
  await d.focus(ok, {scale: 1.5, ms: 600});
  await n6.said;

  // --- 5. A panel's query, and the view behind the status chart -----------------------------------------
  await cut(() => show(grafana.editor, hasQuery));
  const n7 = beat('n7');
  await n7.at(CUES.query);
  await d.focus(cf().locator('.monaco-editor').first(), {scale: 1.6, ms: 900});
  await n7.said;
  const grouped = 'SELECT status, sum(total) FROM orders GROUP BY status;';
  const viewSql = 'SELECT region, status, sales FROM sales_by_status;';
  await cut(async () => { await d.hideCursor(); await show(at('/terminal'), () => typeof window.termSet === 'function'); await term({t: 'cmd', s: grouped}); });
  const n8 = beat('n8');
  const refused = await stage.act('refused', {user: 'west', sql: grouped});
  must(/not supported/.test(refused.out), `GROUP BY is refused (${refused.out})`);
  await n8.at(CUES.refusal);
  await term({t: 'cmd', s: grouped}, {t: 'out', s: refused.out});
  const view = await stage.act('psql', {user: 'west', sql: viewSql});
  must(/377\.50/.test(view.out) && !/378\.00/.test(view.out), `the view holds west's sums (${view.out})`);
  await n8.at(CUES.view);
  await term({t: 'cmd', s: viewSql}, {t: 'out', s: view.out});
  await n8.at(CUES.viewRule);
  await cut(async () => { await config(); await light(2); });
  await n8.said;

  // --- 6. Mia's dashboard, then Leo's ---------------------------------------------------------------------
  await cut(async () => { await show(grafana.dashboard, drawn); await shows('$409.50', [1, 3, 4]); });
  await d.say('n9');
  const n10 = beat('n10');
  await n10.at(CUES.switch);
  await pick('shop-west', 'shop-east');
  await shows('$442.50', [2, 5]);
  await n10.said;

  // --- 7. A new order --------------------------------------------------------------------------------------
  const order = await stage.act('new-order');
  must(String(order.rows) === '6,942.00' && /1 rows? affected/.test(order.inserted), `SQL Server took the order (${JSON.stringify(order)})`);
  await cut(async () => { await d.hideCursor(); await show(at('/sql'), () => typeof window.termSet === 'function'); await term({t: 'cmd', s: order.insert}); });
  const n11 = beat('n11');
  await n11.at(CUES.inserted);
  await term({t: 'cmd', s: order.insert}, {t: 'ok', s: order.inserted});
  await n11.at(CUES.refresh);
  await cut(async () => { await show(grafana.dashboard, drawn); await shows('$499.50', [1, 3, 4, 6]); });
  await n11.at(CUES.east);
  await cut(async () => { await show(grafana.east, drawn); await shows('$442.50', [2, 5]); });
  d.mark('leo-unchanged');
  await n11.said;
  await d.hold("payoff: Leo's total has not moved", 1200);

  d.mark('tagline');
}
