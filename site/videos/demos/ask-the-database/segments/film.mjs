// ask-the-database: one continuous take on the stage's frame page.
//
//   1. The shop's database, and the question put to an assistant that has no way in.
//   2. The two usual ways in, drawn: an export, or the login.
//   3. The BifrostQL host's Program.cs, then the assistant's .mcp.json.
//   4. The same question again: the tools the assistant calls.
//   5. Its answer beside the same question asked in SQL.
//   6. A request to change an order, which the reading tools can't do.
//
// The sessions are real (see upstream.mjs); the take shows their steps at the
// voice's pace and stops when one did not go the way the voice says.
import {showMain, sideFrame, split, stageClient, unsplit} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// ms into a line at which each thing it names appears.
const CUES = {question: 2900, ways: [300, 4300], stale: 2600, all: 7500, ours: 400, program: 9100, server: [10700, 13500], client: 15700, schema: [1700, 4400, 7600], answer: 400, sql: 4300, setting: 2900, still: 7900};
const SQL = `SELECT o.id AS id, c.name AS customer, i.quantity AS quantity, p.name AS product
FROM orders o
JOIN customers c ON c.id = o.customer_id
JOIN order_items i ON i.order_id = o.id
JOIN products p ON p.id = i.product_id
WHERE o.status = 'open'
ORDER BY o.id, i.id`;

export default async function run(d) {
  const stage = stageClient(d);
  const {sessions: {alone, open, change}} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const cut = async (change_) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change_(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const page = (path, ready) => showMain(d, at(path), ready, {cover: false});
  const light = (...marks) => cf().evaluate((ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(Number(l.dataset.mark ?? -1)))), marks);
  const step = (n, from = 0) => cf().evaluate((a) => window.step(...a), [n, 0, from]);
  const session = async (path, s) => { await page(path, () => typeof window.session === 'function'); await cf().evaluate((x) => window.session(x), s.steps); };
  // SQL Server's own answer beside the assistant's.
  const beside = async (endpoint, sql, s) => {
    await split(d, at('/sql'), 0.5);
    for (let i = 0; i < 100 && !sideFrame(d)?.url().endsWith('/sql'); i++) await d.sleep(100);
    const side = sideFrame(d);
    await side.waitForFunction(() => typeof window.consoleSet === 'function');
    await side.evaluate((x) => { window.consoleSet(x); document.getElementById('run').click(); }, {title: 'SQL Server · Shop', endpoint, action: 'sql-rows', request: sql});
    await side.waitForFunction(() => window.consoleRuns === 1, null, {timeout: 15000});
    await answer(s); // the narrower page needs its scroll again
    await d.sleep(500);
  };
  const answer = (s) => step(s.steps.length, s.steps.length - 1);
  const said = (s) => s.steps.at(-1).text;
  const calls = open.steps.map((s, i) => ({...s, i})).filter((s) => s.t === 'call');

  // What the voice claims about the sessions.
  must(calls[0].tool === 'bifrost_schema_overview', `the first call reads the schema (${calls.map((c) => c.tool)})`);
  must(calls.some((c) => c.tool === 'bifrost_query' && c.args.table === 'orders' && /open/.test(JSON.stringify(c.args.filter))), `one call asks for the open orders (${JSON.stringify(calls.map((c) => c.args))})`);
  must(!alone.steps.some((s) => s.t === 'call') && !/Ada Park/.test(said(alone)), 'the first assistant has nothing to go on');
  const {rows} = await stage.act('sql-rows', {sql: SQL});
  // What the tools returned, joined up, is what SQL Server returns: order, customer, quantity and product, row by row.
  const got = (table) => open.steps.filter((s) => s.t === 'answer' && s.data?.table === table).flatMap((s) => s.data.rows ?? []);
  const byId = (table, id) => got(table).find((r) => r.id === id);
  const lines = (list) => [...new Set(list.map((l) => l.join(' ')))].sort().join('; ');
  const returned = lines(got('order_items').map((i) => [i.order_id, byId('customers', byId('orders', i.order_id)?.customer_id)?.name, i.quantity, byId('products', i.product_id)?.name]));
  must(returned === lines(rows.map((r) => [r.id, r.customer, r.quantity, r.product])), `the tools and SQL Server return the same order lines (${returned} / ${JSON.stringify(rows)})`);
  must(change.steps.every((s) => s.t !== 'call' || !/insert|update|delete|mutat|write/i.test(s.tool)) && /only read|read-only|can't|couldn't|cannot/i.test(said(change)), `the change is refused and nothing tried to write (${said(change)})`);
  must([...new Set(rows.map((r) => String(r.id)))].join() === '1,4,5', `orders 1, 4 and 5 are open (${JSON.stringify(rows)})`);
  must(!/bifrost/i.test(said(alone)), 'the assistant with nothing connected knows nothing of BifrostQL');
  for (const r of rows) must(said(open).includes(r.customer) && new RegExp(r.product, 'i').test(said(open)), `the answer names ${r.customer} and ${r.product} (${said(open)})`);
  const open2 = Object.entries(Object.groupBy(rows, (r) => r.customer)).map(([c, l]) => [c, new Set(l.map((r) => r.id)).size]);
  must(JSON.stringify(open2.sort()) === '[["Ada Park",2],["Ben Ortiz",1]]', `two open orders are Ada Park's, one Ben Ortiz's (${JSON.stringify(open2)})`);

  // --- 1. The question, with no way in ------------------------------------------------------------
  await cf().waitForFunction(() => document.body.innerText.includes('order_items'), null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  const n1 = beat('n1');
  const opened = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 0, width: 680, height: 383}, ms: 3000, scale: 1});
  // Asked while the camera moves: a wait before it would open the film on a still picture.
  const [{status: copied}] = (await stage.act('sql-rows', {sql: 'SELECT status FROM orders WHERE id = 2'})).rows;
  must(copied === 'shipped', `order 2, in the drawing, has shipped (${copied})`);
  const [{status}] = (await stage.act('sql-rows', {sql: 'SELECT status FROM orders WHERE id = 1'})).rows;
  must(status === 'open', `order 1 is still open (${status})`);
  await opened;
  await n1.at(CUES.question);
  await cut(async () => { await session('/alone', alone); await step(1); });
  await d.sleep(2600);
  await answer(alone);
  await d.sleep(400);
  d.mark('alone');
  await n1.said;

  // --- 2. The two usual ways ------------------------------------------------------------------------
  await cut(() => page('/ways', () => typeof window.way === 'function'));
  const n2 = beat('n2');
  await n2.at(CUES.ways[0]); await cf().evaluate(() => window.way(0));
  await n2.at(CUES.stale); await cf().evaluate(() => window.stale());
  await n2.at(CUES.ways[1]); await cf().evaluate(() => window.way(1));
  await n2.at(CUES.all); await cf().evaluate(() => window.all());
  await d.sleep(500);
  d.mark('ways');
  await n2.said;

  // --- 3. The server, then the client -----------------------------------------------------------------
  const n3 = beat('n3');
  await n3.at(CUES.ours); await cf().evaluate(() => window.way(2));
  await n3.at(CUES.program);
  await cut(() => page('/program', () => !!document.querySelector('[data-mark="1"]')));
  await n3.at(CUES.server[0]); await light(0);
  await n3.at(CUES.server[1]); await light(0, 1);
  await n3.at(CUES.client);
  await cut(() => page('/client', () => !!document.querySelector('[data-mark="0"]')));
  await light(0);
  d.mark('client');
  await n3.said;

  // --- 4. The same question ------------------------------------------------------------------------------
  await cut(async () => { await session('/session', open); await step(1); });
  const n4 = beat('n4');
  await n4.at(CUES.schema[0]);
  await step(calls[0].i + 1);
  await n4.at(CUES.schema[1]);
  await step(calls[0].i + 2);
  await cf().evaluate(() => window.hit(['customers  ', 'orders  ', 'order_items  ', 'products  ']));
  await n4.at(CUES.schema[2]);
  must(await cf().evaluate(() => window.hit(['order_id -> orders.id', 'customer_id -> customers.id', 'product_id -> products.id'])) > 0, 'the overview shows how the tables connect');
  d.mark('schema');
  await n4.said;
  const n5 = beat('n5');
  const rest = open.steps.length - 1 - (calls[0].i + 2);
  // The call the voice describes gets its table and filter marked, and a longer look.
  const wanted = calls.find((c) => c.tool === 'bifrost_query' && c.args.table === 'orders').i;
  for (let n = calls[0].i + 3; n < open.steps.length; n++) {
    await step(n, calls[0].i + 2);
    if (n === wanted + 1) { await cf().evaluate(() => window.hit(['"filter": {"status": {"_eq": "open"}}', '"status": {"_eq": "open"}'])); await d.sleep(2000); }
    await d.sleep(6600 / rest);
  }
  d.mark('calls');
  await n5.said;

  // --- 5. The answer, and SQL Server's ---------------------------------------------------------------------
  const n6 = beat('n6');
  await n6.at(CUES.answer);
  await answer(open);
  await cf().evaluate(() => window.hit(['Ada Park', 'Ben Ortiz']));
  await n6.at(CUES.sql);
  await cut(() => beside('the same question', SQL, open));
  await cf().evaluate((w) => window.hit(w), [...new Set(rows.map((r) => r.product))]);
  d.mark('agree');
  await n6.said;
  await d.hold('payoff: the assistant and SQL Server agree', 700);

  // --- 6. It can only read -------------------------------------------------------------------------------------
  await cut(async () => { await unsplit(d); await session('/session', change); await step(1); });
  const n7 = beat('n7');
  await d.sleep(1600);
  await answer(change);
  await n7.at(CUES.setting);
  await cut(() => page('/program', () => !!document.querySelector('[data-mark="2"]')));
  await light(2);
  d.mark('writes-off');
  await n7.at(CUES.still);
  await cut(async () => { await session('/session', change); await beside('order 1, now', 'SELECT id, status\nFROM orders\nWHERE id = 1', change); });
  d.mark('still-open');
  await n7.said;
  await d.sleep(500);
  d.mark('tagline');
}
