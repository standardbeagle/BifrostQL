// react-table: one continuous take on the stage's frame page.
//
//   1. An empty React page beside the shop's orders in SQL Server; what an orders screen needs.
//   2. What connects to what, and the setup in the React app: the install, two providers, a proxy.
//   3. OrdersTable.tsx, 15 lines, and the page it gives: 25 of 5,000 orders, names included.
//   4. Sort, the next page, a reload.
//   5. OrdersScreen.tsx: searchFields and a search for "ada"; then the lines that save, and order 1 paid.
//   6. Region "mars": the database refuses, the table says why; where the rule and its wording are.
//   7. 15 lines, 24 lines, and the finished screen.
//
// The app, its requests, its files on disk, SQL Server and the host's settings are
// live; the take stops when an answer is not the one the narration claims.
import {dblclick, showMain, stageClient} from '../../../stage/take.mjs';
import {cuesOf} from '../cues.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const ONE = 'SELECT id, region, status FROM orders WHERE id = 1;';
const REFUSAL = 'We ship to west, east and north only.';
const SETUP = 'npm install @bifrostql/react @tanstack/react-query react react-dom';
const NAMES = ['Ada Park', 'Ben Ortiz', 'Chloe Webb'];

export default async function run(d) {
  const stage = stageClient(d);
  const cf = () => d.cf();
  const desk = (fn, ...args) => cf().evaluate(([f, a]) => window[f](...a), [fn, args]);
  const fits = async () => { const over = await desk('cut'); must(!over.length, `everything fits the picture (${over.join(' | ')})`); };
  const scene = async (name) => { await desk('scene', name); await fits(); await d.sleep(320); };
  const beat = (id) => {
    const start = Date.now(), cue = cuesOf(id, d.sayDurs?.[id]);
    return {said: d.say(id, {wait: false}), at: (word) => d.sleep(Math.max(0, cue(word) - (Date.now() - start)))};
  };
  const mark = async (name) => { await d.sleep(380); await fits(); d.mark(name); };
  const until = async (what, probe, ms = 8000) => {
    for (const end = Date.now() + ms; ;) {
      const got = await probe();
      if (got) return got;
      must(Date.now() < end, what);
      await d.sleep(40);
    }
  };

  // --- The app in the browser window -----------------------------------------------------------------
  const {app} = await stage.state();
  const page = () => d.page.frames().find((f) => f.name() === 'page');
  const T = (id) => page().getByTestId(id);
  const rowsOf = () => page().evaluate(() => [...document.querySelectorAll('tbody tr')].map((r) => [...r.cells].map((c) => c.innerText.trim())));
  const cell = (row, col) => page().locator('tbody tr').nth(row).locator('td').nth(col);
  // The strip: what the page asks of orders, the moment Chromium sends it. An edit stays up over the read that follows it.
  const sent = [];
  let live = false, edit = false;
  const strip = (fn, ...a) => { if (live) desk(fn, ...a).catch(() => {}); };
  d.page.on('request', (r) => {
    if (!r.url().startsWith(`${app.url}/graphql`)) return;
    const {query, variables} = r.postDataJSON() || {};
    const args = /\borders(\([^)]*\))/.exec(query)?.[1];
    if (!args) return;
    const vars = Object.entries(variables || {}).map(([k, v]) => `$${k} = ${JSON.stringify(v)}`).join(', ');
    const e = {r, args: `orders${args}`, vars, write: query.trim().startsWith('mutation'), from: Date.now()};
    sent.push(e);
    if (!edit || e.write) { e.shown = true; strip('request', {args: e.args, vars}); }
  });
  d.page.on('requestfinished', async (r) => {
    const e = sent.find((x) => x.r === r);
    if (!e) return;
    const a = await r.response().then((x) => x.json()).catch(() => null);
    if (!a) return;
    e.ms = Date.now() - e.from;
    e.rows = a.data?.orders?.data; e.total = a.data?.orders?.total; e.answer = a;
    const refused = a.errors?.[0];
    if (e.shown) strip('answer', refused ? `refused: ${refused.extensions?.code}` : e.write ? 'saved' : `${e.rows.length} rows of ${e.total.toLocaleString('en-US')}`, refused ? 'no' : 'ok', refused?.message);
  });
  d.page.on('framenavigated', (f) => { if (f.name() === 'page' && f.url().startsWith(app.url)) desk('address', f.url()).catch(() => {}); });
  // The answer to a request with these arguments, sent after `since`, once the page has drawn it.
  const answered = async (args, since) => {
    const e = await until(`the page sends ${args} (${sent.slice(since).map((x) => x.args)})`, () => sent.slice(since).find((x) => x.args === args && x.answer));
    if (e.rows) await until(`the page shows the rows of ${args}`, async () => String((await rowsOf()).map((r) => r[0])) === String(e.rows.map((r) => r.id)));
    if (live) await until(`the strip shows ${args}`, () => cf().evaluate((a) => document.getElementById('args').textContent === a && document.getElementById('got').className !== 'wait', args));
    return e;
  };
  const step = (name) => stage.act('write', {step: name});
  const go = async (path = '/') => { await desk('go', `${app.url}${path}`); await until('the app loads', () => page()?.url().startsWith(app.url)); };
  const sql = (q) => stage.act('sql', {sql: q});
  const order1 = async (want) => {
    const got = await sql(ONE);
    must(JSON.stringify(got.rows) === JSON.stringify([want]), `order 1 is ${want} in SQL (${JSON.stringify(got.rows)})`);
    return {query: ONE, ...got, lit: true};
  };
  // Parts of the app outlined; the camera stands at rest then.
  const point = async (...locs) => {
    const z = d.uiZoom || 1, bs = [];
    for (const l of locs) bs.push(await d.box(l));
    const x = Math.min(...bs.map((b) => b.x)), y = Math.min(...bs.map((b) => b.y));
    await desk('point', {x: x / z, y: y / z, width: (Math.max(...bs.map((b) => b.x + b.width)) - x) / z, height: (Math.max(...bs.map((b) => b.y + b.height)) - y) / z});
  };
  // Ends when the page stands still at the end it was sent to: a click measured while it still moves lands beside its button.
  const scroll = async (top) => {
    await page().evaluate((t) => window.scrollTo({top: t ? 0 : document.documentElement.scrollHeight, behavior: 'smooth'}), top);
    await until('the page has scrolled', () => page().evaluate((t) => Math.abs(window.scrollY - (t ? 0 : document.documentElement.scrollHeight - window.innerHeight)) < 1, top));
  };
  const at = (text, ...words) => words.map((w) => { const i = text.split('\n').findIndex((l) => l.includes(w)); must(i >= 0, `the file has ${w}`); return i; });
  const countOf = (text) => text.trimEnd().split('\n').length;
  const change = async (row, col, value) => {
    await dblclick(d, cell(row, col));
    await T('edit-input').waitFor({timeout: 3000});
    await d.page.keyboard.press('Control+A');
    await d.page.keyboard.type(value, {delay: 70});
    d.mark(`typed-${value}`);
    await d.moveTo(cell(row + 3, col)); // off the cell, where the refusal will stand
    await d.page.keyboard.press('Enter');
  };

  // --- Off camera: the real table once, so nothing loads for the first time on film -----------------------
  await showMain(d, `${stage.base}/desk`, "typeof window.cut === 'function'", {cover: false});
  await step('table');
  await go();
  await answered('orders(limit: 25, offset: 0)', 0);
  await step('empty');
  await go();
  await until('the empty page is empty', () => page().evaluate(() => document.readyState === 'complete' && !document.body.innerText.trim()));
  live = true;

  // --- 1. An empty page, and 5,000 orders -----------------------------------------------------------------
  const count = await sql('SELECT COUNT(*) AS orders FROM orders;');
  must(String(count.rows) === '5000', `there are 5,000 orders (${count.rows})`);
  const TOP = 'SELECT TOP 5 id, customer_id, region, status\nFROM orders;';
  const top = await sql(TOP);
  must(String(top.rows[0]) === '1,1,west,open', `order 1 is open (${top.rows[0]})`);
  await scene('half');
  await d.stage();
  await d.hideCursor();
  await d.sleep(300);
  await desk('panel', 'right', [{query: 'SELECT COUNT(*) AS orders FROM orders;', ...count}, {query: TOP, ...top}], 'Sample data: 5,000 made-up orders');
  // The result grows into place: rows fading in are too small a change for the pacing check's first two seconds.
  await cf().evaluate(() => { document.getElementById('right').animate([{transform: 'scale(.86)'}, {transform: 'none'}], {duration: 2500, easing: 'linear'}); });
  d.mark('open');
  const n1 = beat('n1');
  await n1.at(/empty/);
  await desk('point', {x: 8, y: 8, width: 502, height: 637});
  await mark('empty-page');
  await n1.at(/5,000/);
  await until('the result stands still', () => cf().evaluate(() => !document.getElementById('right').getAnimations().length));
  await point(cf().locator('#right table').first());
  await mark('5000-orders');
  await n1.at(/needs/);
  await scene('usual');
  for (let i = 0; i < 6; i++) { await desk('usual', i); await d.sleep(170); }
  await mark('usual');
  await n1.said;
  const n2 = beat('n2');
  await desk('one', '<BifrostTable table="orders" … />', 'sorting and paging');
  await d.sleep(450);
  await fits();
  await mark('one-component');
  await n2.at(/search/);
  await desk('one', '<BifrostTable table="orders" … />', 'sorting and paging; search and saving add nine lines');
  await fits();
  await mark('and-saving');
  await n2.said;

  // --- 2. What connects to what, and the setup ---------------------------------------------------------------
  const appTsx = (await step('table')).text && (await stage.act('file', {name: 'src/App.tsx'})).text.split('\n');
  const vite = (await stage.act('file', {name: 'vite.config.ts'})).text.split('\n');
  const between = (lines, a, b) => { const i = lines.findIndex((l) => l.includes(a)), j = lines.findIndex((l, k) => k > i && l === b); must(i >= 0 && j > i, `the file has ${a}`);
    const pad = lines[i].search(/\S/); return lines.slice(i, j + 1).map((l) => l.slice(pad)); };
  await desk('setup', [
    ['1. Install', 'terminal', [SETUP], 'needs a version newer than 0.4.1326'],
    ['2. Two providers', 'src/App.tsx', between(appTsx, '<QueryClientProvider', '    </QueryClientProvider>')],
    ['3. The dev proxy to BifrostQL', 'vite.config.ts', between(vite, 'server: {', '  },')],
  ]);
  await scene('map');
  const n3 = beat('n3');
  await desk('connect', 'bifrost');
  await mark('map');
  await n3.at(/Sam installs/);
  await scene('setup');
  await desk('step', 0);
  await n3.at(/two providers/);
  await desk('step', 1);
  await n3.at(/dev server/);
  await desk('step', 2);
  await mark('setup');
  await n3.said;
  await d.hold('time to read the setup', 900);

  // --- 3. OrdersTable.tsx and its page ------------------------------------------------------------------------
  const table = await stage.act('file', {name: 'src/OrdersTable.tsx'});
  const columns = at(table.text, "'id'", "'customers.name'", "'region'", "'status'");
  const showTable = async () => { await desk('code', {file: 'OrdersTable.tsx', sub: 'the whole file', text: table.text, size: 26, lh: 38}); await scene('code'); };
  await showTable();
  const n4 = beat('n4');
  await n4.at(/BifrostTable/);
  await desk('light', at(table.text, '    <BifrostTable', 'table="orders"'));
  await n4.at(/four/);
  await desk('light', columns);
  await n4.at(/customer's/);
  await desk('mark', "'customers.name'");
  await mark('four-columns');
  await n4.at(/15/);
  must(countOf(table.text) === 15 && await desk('count') === 15, `OrdersTable.tsx has 15 lines (${countOf(table.text)})`);
  await desk('light', []);
  await desk('note', '15 lines', 'the whole file');
  await mark('15-lines');
  await n4.said;

  let since = sent.length;
  await go();
  const n5 = beat('n5');
  await scene('browser');
  const first = await answered('orders(limit: 25, offset: 0)', since);
  must(first.rows.length === 25 && first.total === 5000, `25 of 5,000 orders (${first.rows.length} of ${first.total})`);
  const drawn = await rowsOf();
  must(drawn.every((r, i) => r[1] === first.rows[i].customers.name) && NAMES.every((n) => drawn.some((r) => r[1] === n)), 'the page shows the names');
  await mark('first-page');
  await n5.at(/names/);
  await point(cell(0, 1), cell(5, 1));
  await mark('names');
  await n5.said;

  // --- 4. Sort, next page, reload --------------------------------------------------------------------------------
  await desk('point');
  const n6 = beat('n6');
  since = sent.length;
  await n6.at(/Status/);
  await d.click(T('sort-status'));
  const sorted = await answered('orders(sort: [status_asc], limit: 25, offset: 0)', since);
  must(sorted.rows.length === 25 && sorted.rows.every((r) => r.status === 'open'), 'open orders come first');
  await n6.at(/open/);
  await point(cell(0, 3), cell(5, 3));
  await mark('sorted');
  await n6.at(/Next/);
  await desk('point');
  await scroll(false);
  await d.sleep(150);
  since = sent.length;
  await d.click(T('pagination-next'));
  const next = await answered('orders(sort: [status_asc], limit: 25, offset: 25)', since);
  must(next.rows.length === 25 && !next.rows.some((r) => sorted.rows.some((s) => s.id === r.id)), 'the next 25 are other orders');
  must(await T('pagination-info').innerText() === 'Page 2', 'the page says Page 2');
  await mark('next');
  await until('the address has the page', () => /\?table_size=25&table_sort=status%3Aasc&table_page=1$/.test(page().url()));
  await n6.at(/address/);
  await desk('lit', true);
  await n6.at(/reloading/);
  since = sent.length;
  await d.click(cf().locator('#reload'));
  const again = await answered('orders(sort: [status_asc], limit: 25, offset: 25)', since);
  must(String(again.rows.map((r) => r.id)) === String(next.rows.map((r) => r.id)), 'the reload opens the same page');
  await mark('reloaded');
  await n6.said;
  await d.hold('the same page after the reload', 700);

  // --- 5. Search, then saving --------------------------------------------------------------------------------------
  const search = (await step('search')).text;
  const [field] = at(search, 'searchFields');
  await desk('lit', false);
  await desk('code', {file: 'OrdersScreen.tsx', sub: 'the same table, plus the customer number', text: search, size: 25, lh: 35, gone: [field]});
  await desk('light', at(search, 'customer_id'));
  await scene('code');
  await d.hideCursor();
  const n7 = beat('n7');
  since = sent.length;
  await go();
  await n7.at(/searchFields/);
  await desk('light', []);
  await desk('reveal', [field]);
  await mark('search-fields');
  await n7.at(/customer name/);
  await d.sleep(450);
  await answered('orders(limit: 25, offset: 0)', since);
  must((await rowsOf())[0][0] === '1', 'order 1 is at the top');
  await scene('browser');
  await n7.at(/Sam types/);
  since = sent.length;
  await d.type(T('table-search'), 'ada', {delay: 110, ms: 400, after: 60});
  const ada = await answered('orders(filter: $filter, limit: 25, offset: 0)', since);
  must(ada.total === 1667 && ada.rows.every((r) => r.customers.name === 'Ada Park'), `Ada Park has 1,667 orders (${ada.total})`);
  await point(cell(0, 1), cell(4, 1));
  await mark('ada');
  await n7.said;
  await d.hold("Ada Park's orders", 900);
  await desk('point');
  since = sent.length;
  await d.click(T('table-search'), {ms: 250});
  await d.page.keyboard.press('Control+A');
  await d.page.keyboard.press('Backspace');
  await until('the search is cleared', async () => { const r = await rowsOf(); return r.length === 25 && r[1][0] === '2'; });
  await mark('cleared');

  await order1(['1', 'west', 'open']);
  const n8 = beat('n8');
  await dblclick(d, cell(0, 4));
  await d.sleep(250);
  must(await T('edit-input').count() === 0, 'without onRowUpdate a double click opens nothing');
  const save = (await step('save')).text;
  const saving = [...at(save, 'const update').flatMap((i) => [i, i + 1, i + 2, i + 3]), ...at(save, 'onRowUpdate').flatMap((i) => [i, i + 1, i + 2])];
  must(countOf(save) - countOf(table.text) === 9, `search and saving add nine lines (${countOf(table.text)} to ${countOf(save)})`);
  const show24 = (sub, gone) => desk('code', {file: 'OrdersScreen.tsx', sub, text: save, size: 21.5, lh: 25, gone});
  await show24('', saving);
  await scene('code');
  await d.hideCursor();
  since = sent.length;
  await go();
  await n8.at(/mutation/);
  await desk('reveal', [0, ...saving.slice(0, 3)]);
  await desk('reveal', saving.slice(3, 4));
  await n8.at(/onRowUpdate/);
  await desk('reveal', saving.slice(4));
  await mark('saving-code');
  await fits();
  await answered('orders(limit: 25, offset: 0)', since);
  await n8.at(/double-clicks/);
  await scene('browser');
  edit = true;
  since = sent.length;
  await change(0, 4, 'paid');
  const saved = await answered('orders(update: $detail)', since);
  must(saved.vars === '$detail = {"id":1,"status":"paid"}' && JSON.stringify(saved.answer) === '{"data":{"orders":1}}', `order 1 is saved (${saved.vars} ${JSON.stringify(saved.answer)})`);
  await until('the page shows order 1 as paid', async () => { const [r] = await rowsOf(); return r[0] === '1' && r[4] === 'paid'; });
  const paid = await order1(['1', 'west', 'paid']);
  await n8.at(/Order 1/);
  await point(cell(0, 4));
  await n8.at(/SQL/);
  await desk('panel', 'sql', [paid]);
  await mark('paid');
  await n8.said;
  await d.hold('paid on the page and in SQL', 900);

  // --- 6. A region the shop doesn't ship to -----------------------------------------------------------------------------
  await desk('point');
  await cf().evaluate(() => document.getElementById('sql').classList.remove('on'));
  const n9 = beat('n9');
  since = sent.length;
  await change(0, 3, 'mars');
  const mars = await answered('orders(update: $detail)', since);
  must(mars.vars === '$detail = {"id":1,"region":"mars"}' && mars.answer.errors?.[0].message === REFUSAL, `the refusal (${JSON.stringify(mars.answer)})`);
  const error = T('cell-error-1-region');
  await error.waitFor({timeout: 3000});
  must(await error.innerText() === REFUSAL && await error.getAttribute('role') === 'alert', 'the sentence stands under the cell');
  must((await rowsOf())[0][3].startsWith('west') && await T('edit-input').count() === 0, 'the cell shows west again');
  await order1(['1', 'west', 'paid']);
  await n9.at(/We ship/);
  await point(cell(0, 3));
  await mark('refused');
  const check = (await stage.act('file', {name: 'db/orders.sql'})).text.split('\n').find((l) => l.includes('CK_orders_region'));
  const {rules} = await stage.act('rules');
  must(rules.length === 2 && rules[1].includes(REFUSAL) && rules[0] === 'dbo.orders.status { enum-values: open,paid,shipped,cancelled }', `the host's two rules (${rules})`);
  must(!save.includes('ship to') && !save.includes('mars') && !save.includes('north'), 'the React file holds no region rule');
  await desk('host', check, rules);
  await d.hideCursor();
  await n9.at(/The rule/);
  await scene('host');
  await desk('hostLight', 'check');
  await mark('rule');
  await n9.at(/wording/);
  await desk('hostLight', 'words');
  await mark('wording');
  await n9.at(/wrote/);
  await desk('hostLight', 'check', 'words', 'none');
  await mark('no-rule-in-react');
  await n9.said;
  edit = false;

  // --- 7. 15 lines, 24 lines, and the screen in use ------------------------------------------------------------------------
  const added = [1, ...saving, ...at(save, 'customer_id', 'searchFields')];
  await showTable();
  const n10 = beat('n10');
  await n10.at(/15/);
  await desk('note', '15 lines', 'sorting and paging');
  await mark('recap-15');
  await n10.at(/24/);
  await show24('the whole file', []);
  await desk('light', [0, ...added]);
  must(countOf(save) === 24 && await desk('count') === 24, `OrdersScreen.tsx has 24 lines (${countOf(save)})`);
  await desk('note', '24 lines', 'plus number, search, saving');
  await mark('recap-24');
  await fits();
  since = sent.length;
  await go();
  await n10.at(/refusal/);
  await desk('note', '0 lines', 'for showing the refusal');
  await mark('refusal-0');
  await n10.said;
  await answered('orders(limit: 25, offset: 0)', since);
  must((await rowsOf())[0][4] === 'paid', 'order 1 is paid on a fresh page');
  await scene('browser');
  await point(cell(0, 0), cell(0, 4));
  await mark('payoff');
  await desk('panel', 'sql', [await order1(['1', 'west', 'paid'])]);
  await mark('payoff-sql');
  // The last line is spoken over Sam's screen; its end runs 0.6 s into the card.
  await beat('n11').said;

  d.mark('tagline');
}
