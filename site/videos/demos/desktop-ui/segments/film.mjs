// desktop-ui: a tour of the desktop app in one continuous take on the
// stage's frame page, on one database (Larkspur) and one story: order 1,
// Ashgrove School's, and the question "what's still open, and who buys the
// most?".
//
//   1. Connect: the start screen; one click on the saved server "Larkspur".
//   2. Browse and edit: the raw row in SQL Server beside the grid (what the
//      foreign key and the MONEY type did to it), the edit form, an in-place
//      edit read back from SQL, two sort keys, a filter chip, grouping with a
//      sum, Export, and Ctrl+G to one record.
//   3. Relationships: order 1's lines in a side column, Ctrl+K to a customer's
//      row, its orders nested beneath it, and the ER diagram.
//   4. Build: the query builder's inferred join and its SQL, the SQL console's
//      plain error, a query plan, and a generated form, run on real rows.
//   5. Insight: two charts, a pivot, a grouped report, and a dashboard whose
//      tiles filter each other.
//   6. Look after it: index health, the index advisor, the live monitor and a
//      column profile.
//   7. Change it: a new table, created in the console, is in the list with a
//      grid and a form after a schema reload; then the Metadata pane.
//   8. Trust: a second bifrostui on a SELECT-only login: read-only grid, a
//      refused UPDATE in plain words, in the light theme.
//
// Neither UI gets any metadata: the film's claim is that none is needed.
// Everything on screen is real: two bifrostui --headless processes on the
// Larkspur database (one per login); every click, save and Run is a real
// request; the SQL is real. The take throws when a claim does not hold.
import fs from 'node:fs';
import {stageClient, sideFrame, dblclick, secs} from '../../../stage/take.mjs';

const SPEC = JSON.parse(fs.readFileSync(new URL('../demo.json', import.meta.url), 'utf8'));
const TEXT = Object.fromEntries(SPEC.narration.segments.map((l) => [l.id, l.text]));

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

const ORDER = 1, FROM = 'Packed', EDIT_TO = 'Shipped';
const RAW = `SELECT CustomerId, OrderDate,\n       Status, Total\n  FROM dbo.SalesOrder\n WHERE OrderId = ${ORDER}`;
const CHART = 'Sales by status', CHART2 = 'Sales by channel';
// Facts of the seed (db/schema.sql) after the take's edit; the take asserts each against SQL Server.
const OPEN_ORDERS = 14;
const TOP_OPEN = {channel: 'Trade', total: '4,124.69'};

// Off camera: the owner's start screen, in the dark theme; the SQL page ready behind it.
export async function setup(d) {
  const side = await waitSide(d, (f) => /:5352\//.test(f.url()));
  const dark = side.getByRole('radio', {name: 'Dark'});
  await dark.waitFor({state: 'attached', timeout: 30000});
  await dark.evaluate((b) => b.click());
  await side.waitForFunction(() => getComputedStyle(document.body).backgroundColor.match(/\d+/g)?.slice(0, 3).every((c) => Number(c) < 80), null, {timeout: 5000});
  await side.getByRole('button', {name: 'Connect to Larkspur'}).waitFor({timeout: 30000});
  await d.cf().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 30000});
  await d.cf().evaluate((x) => window.consoleSet(x), {title: 'SQL Server · Larkspur', endpoint: 'sqlcmd · the raw row', action: 'sql-rows', request: RAW,
    hero: {column: 'Status', label: 'Status in SQL Server'}});
}

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const READER = st.db.reader;
  const cf = () => d.cf();
  const side = sideFrame(d);
  // Start a narration line. `at(phrase)` waits until the voice is about to say the
  // phrase (placed by its share of the text), so an action lands on its own words.
  const line = (id) => {
    const start = Date.now(), ms = (d.sayDurs?.[id] ?? 0) * 1000;
    const done = d.say(id, {wait: false});
    const at = async (phrase) => {
      const i = TEXT[id].indexOf(phrase);
      must(i >= 0, `line ${id} says "${phrase}"`);
      const left = start + ms * i / TEXT[id].length - 250 - Date.now();
      if (left > 0) await d.sleep(left);
    };
    return {done, at};
  };
  const cut = async (change) => {
    await d.unfocus({ms: 250});
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(250); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(180); }
  };
  const textBox = async (loc) => {
    const b = await d.box(loc);
    const r = await loc.evaluate((el) => {
      const rg = document.createRange(); rg.selectNodeContents(el);
      const t = rg.getBoundingClientRect(), e = el.getBoundingClientRect();
      return {dx: (t.left - e.left) / e.width, w: t.width / e.width, dy: (t.top - e.top) / e.height, h: t.height / e.height};
    });
    return {x: b.x + r.dx * b.width, y: b.y + r.dy * b.height, width: Math.max(40, b.width * r.w), height: Math.max(16, b.height * r.h)};
  };
  const rows = async (sql) => (await stage.act('sql-rows', {sql})).rows;
  const runOnce = async () => {
    const n = await cf().evaluate(() => window.consoleRuns);
    const run = cf().getByRole('button', {name: /^Run/});
    await d.click(run, {after: 150});
    // The Run button sits at the stage console's top-right corner; a press that
    // lands on its edge is repeated on the button itself.
    const ran = (t) => cf().waitForFunction((k) => window.consoleRuns === k + 1, n, {timeout: t}).then(() => true, () => false);
    if (!(await ran(3000))) {
      await run.evaluate((b) => b.click());
      await cf().waitForFunction((k) => window.consoleRuns === k + 1, n, {timeout: 30000});
    }
  };
  // A native <select> opens no popup on camera: the cursor goes to it, a click sounds, the value is set.
  const pick = async (sel, option, after = 350) => {
    const b = await d.box(sel);
    await d.moveTo(b.x + b.width / 2, b.y + b.height / 2, {ms: 350});
    d.sfx('click');
    await sel.selectOption(option);
    await d.sleep(after);
  };
  const pane = async (name) => {
    await d.click(side.getByRole('group', {name: 'Editor pane'}).getByRole('button', {name, exact: true}), {after: 400});
  };
  // A small chapter title, top of the frame, gone before the next beat.
  const chapter = (text) => d.badge(text, '', {tone: 'info', mode: 'stamp', at: 'bottom', holdMs: 1300, sfx: false});
  const grid = () => side.locator('table:has(td[data-col-id])').first();
  const rowBy = (col, id) => grid().locator('tbody tr', {has: side.locator(`td[data-col-id="${col}"]:text-is("${id}")`)}).first();
  const cell = (id, col) => rowBy('orderId', id).locator(`td[data-col-id="${col}"]`);
  const head = (label) => side.locator('thead th', {has: side.getByRole('button', {name: label, exact: true})}).first();
  // Scroll a grid sideways: to its start, or until a cell stands clear of the pinned row-actions column.
  const scrollGrid = async (c, toStart = false) => {
    await c.evaluate((td, start) => {
      let box = td.parentElement;
      while (box && !(box.scrollWidth > box.clientWidth && /auto|scroll/.test(getComputedStyle(box).overflowX))) box = box.parentElement;
      if (!box) return; // the grid fits
      const pinned = td.closest('tr').querySelector('td[data-col-id="_actions"]').getBoundingClientRect().left;
      if (start) box.scrollTo({left: 0, behavior: 'smooth'});
      else box.scrollBy({left: Math.max(0, td.getBoundingClientRect().right - pinned + 8), behavior: 'smooth'});
    }, toStart);
    await d.sleep(500);
  };
  const inView = (c) => c.evaluate((td) => {
    const r = td.getBoundingClientRect();
    return r.left >= 0 && r.right <= td.closest('tr').querySelector('td[data-col-id="_actions"]').getBoundingClientRect().left + 1;
  });
  const ids = async () => (await grid().locator('tbody td[data-col-id="orderId"]').allInnerTexts()).map((t) => Number(t.trim()));

  must(st.db.name === 'Larkspur' && st.db.rows.orders === 60, `seeded Larkspur (${JSON.stringify(st.db)})`);
  const [o] = await rows(`SELECT o.Status AS s, o.Total AS t, c.Name AS n, c.CustomerId AS c FROM dbo.SalesOrder o JOIN dbo.Customer c ON c.CustomerId = o.CustomerId WHERE o.OrderId = ${ORDER}`);
  must(o.s === FROM, `order ${ORDER} starts ${FROM} (${o.s})`);
  const lines = await rows(`SELECT p.Name AS n FROM dbo.OrderLine l JOIN dbo.Product p ON p.ProductId = l.ProductId WHERE l.OrderId = ${ORDER} ORDER BY l.OrderLineId`);
  must(lines.length === 2, `order ${ORDER} has two lines (${lines.length})`);
  const money = (v) => Number(v).toLocaleString('en-US', {minimumFractionDigits: 2, maximumFractionDigits: 2});

  // ===== 1. Connect: the saved server, one click =========================================
  const saved = side.getByRole('button', {name: 'Connect to Larkspur'});
  await saved.evaluate((b) => b.scrollIntoView({block: 'center'}));
  await d.stage();
  const n1 = line('n1');
  await n1.at("So let's open");
  await d.label(saved, 'saved server · one click', {tone: 'good'});
  await n1.done;
  await d.clearLabels();
  await d.click(saved, {after: 0});
  const t0 = Date.now();
  const tables = side.getByRole('navigation', {name: 'Tables'});
  const salesLink = tables.getByRole('link', {name: /^Sales Order \d+ columns, 60 rows/});
  await salesLink.waitFor({timeout: 30000});
  const connectMs = Date.now() - t0;
  must(connectMs < 5000, `connected in ${connectMs} ms`);
  console.log(`[take] connected ${connectMs} ms`);
  await d.unfocus({ms: 350});
  const n2 = line('n2');
  await d.frame([tables], {pad: 30, ms: 500, max: 1.8});
  chapter('1 · Connect');
  await d.label(tables.getByRole('link', {name: /^Order Line/}), `connected in ${secs(connectMs)} · row counts`, {tone: 'good'});
  await n2.at('This is the part');
  await d.clearLabels();
  await d.unfocus({ms: 600});
  await n2.done;
  const n2b = line('n2b');
  await d.click(salesLink, {after: 150});
  await side.waitForSelector('td[data-col-id="total"]', {timeout: 30000});
  await d.unfocus({ms: 400});
  await park(d);
  await n2b.done;

  const heads = (await side.locator('thead th').allInnerTexts()).map((h) => h.trim());
  must(st.db.labels === undefined && heads.includes('Customer ID') && heads.includes('Order Date'), `headings come from the column names, with no metadata (${heads.join('|')})`);
  must((await cell(ORDER, 'customerId').innerText()).trim() === o.n, `order ${ORDER}'s customer shows as ${o.n}`);
  must((await cell(ORDER, 'total').innerText()).trim() === money(o.t), `order ${ORDER}'s total reads as money (${o.t})`);

  // ===== 2. Browse and edit ==============================================================
  chapter('2 · Browse and edit');
  const n3 = line('n3');
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.split(undefined, 0.4));
    await d.sleep(400);
    // Narrowed below 768 px, the editor shows its table list as a drawer over the grid: close it.
    const nav = side.getByRole('navigation', {name: 'Tables'});
    if (await nav.isVisible() && (await nav.boundingBox())?.width > 0) {
      await side.getByRole('button', {name: 'Toggle sidebar'}).evaluate((b) => b.click());
      await d.sleep(400);
    }
    await d.stage();
  });
  await n3.at('straight out');
  await runOnce();
  const rawRow = (await cf().evaluate(() => window.consoleLast)).rows?.[0];
  must(rawRow && String(rawRow.CustomerId) === String(o.c) && /\.\d{4}$/.test(String(rawRow.Total)), `SQL holds customer ${o.c} and a 4-place total (${JSON.stringify(rawRow)})`);
  await park(d);
  await d.unfocus({ms: 300});
  await n3.done;
  const n4 = line('n4');
  // The callouts sit on the console's column headings, never on the editor's cells.
  const rawHead = (col) => cf().locator('table').first().locator('th', {hasText: col}).first();
  await n4.at('It followed');
  await d.label(rawHead('CustomerId'), `${o.c} → ${o.n} · foreign key`, {tone: 'good'});
  await n4.at('because the total');
  await scrollGrid(cell(ORDER, 'total'));
  must(await inView(cell(ORDER, 'total')), "the grid's Total is on camera");
  await d.label(rawHead('Total'), `${rawRow.Total} → ${money(o.t)} · MONEY`, {tone: 'good'});
  d.mark('hook');
  must((await cell(ORDER, 'customerId').innerText()).trim() === o.n, 'the customer cell still reads its name');
  await n4.done;
  const n5 = line('n5');
  await d.clearLabels();
  await scrollGrid(cell(ORDER, 'status'), true);
  await d.moveTo(cell(ORDER, 'orderDate'), {ms: 400}); // the row's actions show under the pointer
  await d.click(rowBy('orderId', ORDER).locator('td[data-col-id="_actions"]').getByRole('button', {name: /edit/i}).first(), {after: 300});
  const form = side.getByRole('dialog');
  await form.getByText(`Sales Order: ${ORDER}`).waitFor({timeout: 10000});
  await park(d);
  await d.frame([form], {pad: 20, ms: 500, max: 1.6});
  const field = (l) => form.getByLabel(l).first();
  await n5.at('a list you can');
  await d.label(field(/^Customer ID/), 'foreign key → a list', {tone: 'info'});
  await n5.at('the date has');
  await d.label(field(/^Order Date/), 'DATE → a calendar', {tone: 'info'});
  await n5.at('the status knows');
  await d.label(field(/^Status/), 'NVARCHAR(20) → 20 letters', {tone: 'info'});
  d.mark('probe-edit');
  await n5.done;
  await d.clearLabels();
  const n5b = line('n5b');
  await d.click(form.getByRole('button', {name: 'Cancel'}), {after: 200});
  await form.waitFor({state: 'hidden', timeout: 5000});
  await park(d);
  await d.unfocus({ms: 600});
  await n5b.done;

  const n6 = line('n6');
  await d.frame([cell(ORDER, 'orderId'), cell(ORDER, 'status'), cell(ORDER, 'total')], {pad: 40, ms: 500, max: 1.8});
  await n6.at('double-click');
  await dblclick(d, cell(ORDER, 'status'));
  await cell(ORDER, 'status').locator('input').waitFor({timeout: 5000});
  await d.page.keyboard.press('ControlOrMeta+A');
  await d.page.keyboard.type(EDIT_TO, {delay: 70});
  await d.page.keyboard.press('Enter');
  // The unsaved bar pushes the heading under the pointer, whose card hides the edit.
  await park(d);
  await n6.at('save it');
  const saveAll = side.getByRole('button', {name: 'Save all'});
  await d.frame([cell(ORDER, 'status'), saveAll], {pad: 40, ms: 400, max: 1.6});
  await d.click(saveAll, {after: 200});
  await saveAll.waitFor({state: 'detached', timeout: 15000});
  await waitStatus(side, ORDER, EDIT_TO);
  await park(d);
  await n6.done;
  const n7 = line('n7');
  await d.unfocus({ms: 300});
  await runOnce();
  const back1 = await cf().evaluate(() => window.consoleLast);
  must(back1.rows?.[0]?.Status === EDIT_TO, `the console reads ${EDIT_TO} back from SQL (${JSON.stringify(back1).slice(0, 160)})`);
  await park(d);
  await d.frame([cf().getByTestId('hero'), cell(ORDER, 'status')], {pad: 30, ms: 600, max: 1.6});
  await n7.done;

  // The editor full frame: a foreign-key sort, a filter chip, Ctrl+G.
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.solo());
    await d.sleep(500);
    await d.stage();
  });
  const n8 = line('n8');
  await d.frame([side.locator('thead').first(), side.locator('tbody tr').nth(5)], {pad: 30, ms: 500, max: 1.3});
  await n8.at('sort these');
  await d.click(head('Customer ID').getByRole('button', {name: 'Customer ID', exact: true}), {after: 0});
  await park(d); // a resting pointer on a heading opens its column card over the rows
  await side.waitForFunction(() => /sort=customerId/i.test(location.search), null, {timeout: 10000});
  await d.sleep(700);
  const firstNames = (await grid().locator('tbody td[data-col-id="customerId"]').allInnerTexts()).map((t) => t.trim());
  must(firstNames[0] && firstNames[0] <= firstNames[firstNames.length - 1], `the FK column sorts by its label (${firstNames.join('|')})`);
  await park(d);
  await n8.done;
  const n9 = line('n9');
  await n9.at('click Total');
  await d.page.keyboard.down('Shift');
  await d.click(head('Total').getByRole('button', {name: 'Total', exact: true}), {after: 0});
  await d.page.keyboard.up('Shift');
  await park(d);
  await head('Total').getByTestId('sort-rank').waitFor({timeout: 10000});
  must((await head('Total').getByTestId('sort-rank').innerText()).trim() === '2', 'Total is the second sort key');
  await d.sleep(600);
  const sorted = await ids();
  const want = (await rows(`SELECT TOP ${sorted.length} o.OrderId AS i FROM dbo.SalesOrder o JOIN dbo.Customer c ON c.CustomerId = o.CustomerId ORDER BY c.Name, o.Total, o.OrderId`)).map((r) => Number(r.i));
  must(JSON.stringify(sorted) === JSON.stringify(want), `the server sorts by customer name, then total (${sorted} vs ${want})`);
  await park(d);
  await d.frame([head('Customer ID'), head('Total')], {pad: 40, ms: 500, max: 1.8});
  await n9.done;
  const n10 = line('n10');
  const tools = side.getByRole('region', {name: 'Table tools'});
  const colPick = tools.locator('[data-slot="select-trigger"]').first();
  const search = tools.locator('input[type="search"]');
  await d.frame([colPick, search], {pad: 40, ms: 500, max: 1.6});
  await n10.at('search the Status');
  await d.click(colPick, {after: 300});
  await d.click(side.getByRole('option', {name: /^Status$/}), {after: 250});
  await d.click(search, {after: 100, sfx: false});
  await d.page.keyboard.type('Open', {delay: 80});
  await d.page.keyboard.press('Enter');
  const chips = side.getByRole('list', {name: 'Active filters'});
  await chips.waitFor({timeout: 10000});
  const [{n: openCount}] = await rows(`SELECT COUNT(*) AS n FROM dbo.SalesOrder WHERE Status LIKE '%Open%'`);
  await side.getByText(new RegExp(`${openCount} rows`)).first().waitFor({timeout: 10000});
  await park(d);
  must(Number(openCount) === OPEN_ORDERS, `${OPEN_ORDERS} orders are open (${openCount})`);
  await d.frame([chips, side.getByText(new RegExp(`${openCount} rows`)).first()], {pad: 40, ms: 600, max: 1.4});
  await n10.done;
  // Clear the chip off camera-time: it is the next beat's first action.
  await d.click(chips.getByRole('button', {name: /^Remove filter/}).first(), {after: 150});
  await park(d);

  const n10b = line('n10b');
  await d.unfocus({ms: 300});
  const choose = async (name, option) => {
    await d.click(side.getByRole('combobox', {name}), {after: 300});
    await d.click(side.getByRole('option', {name: option, exact: true}), {after: 300});
  };
  await n10b.at('group the orders');
  await choose('Group grid by column', 'Status');
  await side.getByText('3 groups').waitFor({timeout: 10000});
  await n10b.at('add up');
  await choose('Group sum column', 'Sum Total');
  const [{t: openSum}] = await rows(`SELECT CAST(SUM(Total) AS DECIMAL(12,2)) AS t FROM dbo.SalesOrder WHERE Status = 'Open'`);
  const openMoney = side.getByText(money(openSum), {exact: true}).first();
  await openMoney.waitFor({timeout: 10000});
  await park(d);
  await d.frame([side.getByText('Grouped by Status'), side.getByText('3 groups'), openMoney], {pad: 50, ms: 600, max: 1.8});
  d.mark('probe-group');
  await n10b.done;
  const n10c = line('n10c');
  await d.unfocus({ms: 300});
  await choose('Group grid by column', 'No grouping');
  await park(d);
  await n10c.at("there's a button");
  await d.click(side.getByRole('button', {name: 'Export', exact: true}), {after: 200});
  const csv = side.getByRole('menuitem', {name: 'CSV'});
  await csv.waitFor({timeout: 5000});
  await d.frame([side.getByRole('button', {name: 'Export', exact: true, includeHidden: true}), csv], {pad: 90, ms: 500, max: 1.8});
  d.mark('probe-export');
  await n10c.done;
  await d.page.keyboard.press('Escape');
  await csv.waitFor({state: 'hidden', timeout: 5000});
  await park(d);

  const n11 = line('n11');
  await d.unfocus({ms: 300});
  await grid().locator('tbody td[data-col-id="orderId"]').first().focus();
  await n11.at('Control G');
  await d.page.keyboard.press('Control+g');
  const goto = side.getByRole('dialog', {name: 'Go to record'});
  await goto.waitFor({timeout: 5000});
  await d.frame([goto], {pad: 40, ms: 400, max: 1.6});
  await d.page.keyboard.type(String(ORDER), {delay: 140});
  await d.sleep(350);
  await d.page.keyboard.press('Enter');
  await goto.waitFor({state: 'hidden', timeout: 10000});
  await side.getByTestId('record-scope').waitFor({timeout: 10000});
  await d.sleep(500);
  must((await ids()).join() === String(ORDER), 'Go to record shows the one order');
  await park(d);
  await d.frame([side.getByTestId('record-scope'), cell(ORDER, 'status')], {pad: 40, ms: 500, max: 1.6});
  await n11.done;

  // ===== 3. Relationships ================================================================
  chapter('3 · Relationships');
  const n12 = line('n12');
  await d.unfocus({ms: 300});
  // The order-line count is the last data column: scroll the grid to its end, clear of the pinned row-actions column.
  const sideCol = rowBy('orderId', ORDER).getByRole('button', {name: 'Open in side column'}).last();
  await sideCol.evaluate((b) => { for (let e = b.parentElement; e; e = e.parentElement) if (e.scrollWidth > e.clientWidth && /auto|scroll/.test(getComputedStyle(e).overflowX)) e.scrollLeft = e.scrollWidth; });
  await d.sleep(200);
  await n12.at('open them');
  await d.click(sideCol, {after: 400});
  const lineCells = lines.map((l) => side.getByRole('link', {name: l.n, exact: true}).or(side.getByText(l.n, {exact: true})).last());
  for (const c of lineCells) await c.waitFor({timeout: 10000});
  await park(d);
  const crumb = side.getByText(`from Sales Order #${ORDER}`);
  await crumb.waitFor({timeout: 10000});
  d.mark('probe-side');
  await d.frame([crumb, ...lineCells], {pad: 60, ms: 700, max: 1.4});
  await n12.done;

  // Ctrl+K: schema objects and rows in one dialog; the row hit opens the Data pane on that row.
  const n13 = line('n13');
  await d.unfocus({ms: 300});
  await n13.at('Control K');
  await d.page.keyboard.press('Control+k');
  const finder = side.getByRole('dialog', {name: 'Search the database'});
  await finder.waitFor({timeout: 5000});
  await d.frame([finder], {pad: 30, ms: 500, max: 1.3});
  await n13.at('type Ashgrove');
  await d.page.keyboard.type('Ashgrove', {delay: 90});
  const foundRow = finder.getByRole('button', {name: `Open row ${o.c} of Customer in the Data pane`});
  await foundRow.waitFor({timeout: 20000});
  d.mark('probe-search');
  await n13.at('open that row');
  await d.click(foundRow, {after: 300});
  await finder.waitFor({state: 'hidden', timeout: 10000});
  await side.waitForSelector('td[data-col-id="city"]', {timeout: 20000});
  const custRow = side.locator('table:has(td[data-col-id]) tbody tr', {has: side.locator(`td[data-col-id="name"]:text-is("${o.n}")`)}).first();
  await custRow.waitFor({timeout: 10000});
  await d.unfocus({ms: 300});
  await n13.done;
  const n13b = line('n13b');
  await d.click(custRow.locator('td[data-col-id="city"]'), {after: 300});
  const grids = side.locator('table:has(td[data-col-id])');
  await grids.nth(1).waitFor({timeout: 10000});
  const nestedOrder = grids.nth(1).locator('tbody tr', {has: side.locator(`td[data-col-id="orderId"]:text-is("${ORDER}")`)}).first();
  await nestedOrder.waitFor({timeout: 10000});
  must((await nestedOrder.locator('td[data-col-id="status"]').innerText()).trim() === EDIT_TO, `the customer's order ${ORDER} reads ${EDIT_TO}`);
  await park(d);
  const nestedBox = await grids.nth(1).boundingBox();
  const rowH = (await nestedOrder.boundingBox())?.height || 0;
  console.log(`[take] nested detail grid ${Math.round(nestedBox?.height || 0)} px tall, row ${Math.round(rowH)} px`);
  must(nestedBox && nestedBox.height >= rowH * 3, `the nested detail grid shows its header and rows (${JSON.stringify(nestedBox)})`);
  await d.frame([custRow, grids.nth(1)], {pad: 30, ms: 600, max: 1.3});
  await n13b.done;
  const n14 = line('n14');
  await d.unfocus({ms: 300});
  await pane('ER diagram');
  const erd = side.locator('.erd-canvas');
  await erd.waitFor({timeout: 15000});
  for (const t of ['Customer', 'Sales Order', 'Order Line', 'Product']) await erd.getByText(t, {exact: true}).first().waitFor({timeout: 15000});
  await park(d);
  await d.frame([erd], {pad: 10, ms: 600, max: 1.2});
  d.mark('probe-erd');
  await n14.done;
  const n15 = line('n15');
  const erdTools = side.getByRole('group', {name: 'Diagram tools'});
  await n15.at('pick one table');
  await pick(erdTools.getByRole('combobox').first(), {label: 'Customer'}, 900);
  await park(d);
  await d.frame([erdTools, erd.locator('.react-flow__node').nth(0), erd.locator('.react-flow__node').nth(1)], {pad: 30, ms: 600, max: 1.6});
  d.mark('probe-erd-hop');
  await n15.done;

  // ===== 4. Build ========================================================================
  chapter('4 · Build');
  const n16 = line('n16');
  await pane('Query builder');
  const add = async (t) => {
    await d.click(side.getByRole('button', {name: `Add ${t}`}), {after: 350});
    await side.getByRole('button', {name: `Remove ${t}`}).waitFor({timeout: 10000});
  };
  await n16.at('add both');
  await add('Sales Order');
  await add('Customer');
  await n16.done;
  const n17 = line('n17');
  const join = side.locator('.qbe').getByText(/CustomerId\s*=\s*.*CustomerId/i).first();
  await join.waitFor({timeout: 15000});
  await park(d);
  await d.frame([side.locator('.qbe-canvas'), join], {pad: 30, ms: 600, max: 1.5});
  await d.label(join, 'inferred from the foreign key', {tone: 'good'});
  d.mark('probe-qbe');
  await n17.done;
  await d.clearLabels();
  const n18 = line('n18');
  const tick = async (col) => {
    await d.click(side.locator('.qbe').getByRole('checkbox', {name: col, exact: true}), {after: 200});
  };
  await n18.at('tick the columns');
  await tick('Name');
  await tick('Status');
  await tick('Total');
  await n18.at('run it');
  await d.click(side.locator('.qbe').getByRole('button', {name: 'Run', exact: true}), {after: 300});
  await side.locator('.qbe table').first().waitFor({timeout: 20000});
  await d.sleep(500);
  await park(d);
  await d.frame([side.locator('.qbe table').first()], {pad: 30, ms: 500, max: 1.6});
  await n18.done;
  const ashRow = side.locator('.qbe table tbody tr').filter({hasText: o.n}).filter({hasText: /575/}).first();
  must(await ashRow.count() === 1, `the joined result holds ${o.n}'s order`);
  await d.frame([ashRow], {pad: 40, ms: 500, max: 1.3});
  const n18a = line('n18a');
  await d.label(ashRow, `order ${ORDER} · joined to its customer`, {tone: 'good'});
  await n18a.done;
  await d.clearLabels();
  const n18b = line('n18b');
  const genSql = side.locator('.qbe').getByText(/\bJOIN\b/).first();
  if (!(await genSql.isVisible().catch(() => false))) await d.click(side.locator('.qbe').getByRole('button', {name: 'View SQL'}), {after: 300});
  await genSql.waitFor({timeout: 15000});
  await park(d);
  await d.frame([await textBox(genSql)], {pad: 40, ms: 600, max: 2.0});
  await d.label(await textBox(genSql), 'the SQL it wrote', {tone: 'good'});
  d.mark('probe-qbe-run');
  await n18b.done;
  await d.clearLabels();
  await d.sleep(500);
  const n19 = line('n19');
  await pane('SQL');
  const editor = side.locator('.sql-console .cm-content');
  await editor.waitFor({timeout: 10000});
  await d.click(editor, {after: 100, sfx: false});
  await n19.at('several statements');
  await d.page.keyboard.insertText(`SELECT COUNT(*) AS open_orders FROM dbo.SalesOrder WHERE Status = 'Open';\nSELECT Nme FROM dbo.Customer;`);
  await n19.at('so you can see');
  const sqlRun = side.locator('.sql-console').getByRole('button', {name: /^Run/});
  await d.click(sqlRun, {after: 300});
  await n19.done;
  const sqlErr = side.locator('.sql-console').getByText(/Statement 2 · error at line 2\b/).first();
  await sqlErr.waitFor({timeout: 20000});
  must(/Invalid column name 'Nme'/.test(await side.locator('.sql-console').innerText()), 'the error carries the database message');
  await park(d);
  const nmeMsg = side.locator('.sql-console').getByText(/Invalid column name 'Nme'/).first();
  await d.frame([await textBox(sqlErr), await textBox(nmeMsg)], {pad: 60, ms: 600, max: 2.0});
  d.mark('probe-sql');
  await d.say('n19b');
  const n19c = line('n19c');
  await d.unfocus({ms: 300});
  await d.click(editor, {after: 80, sfx: false});
  await d.page.keyboard.press('ControlOrMeta+A');
  await d.page.keyboard.insertText('SELECT c.Name, SUM(o.Total) AS Spent\n  FROM dbo.SalesOrder o\n  JOIN dbo.Customer c ON c.CustomerId = o.CustomerId\n GROUP BY c.Name');
  await n19c.at('ask it to explain');
  await d.click(side.locator('.sql-console').getByRole('button', {name: 'Explain', exact: true}), {after: 300});
  const plan = side.getByRole('dialog', {name: /Estimated plan/});
  await plan.locator('.react-flow__node').nth(3).waitFor({timeout: 20000});
  await park(d);
  await d.sleep(500);
  const nodes = plan.locator('.react-flow__node');
  await d.frame([nodes.filter({hasText: 'SELECT'}).first(), nodes.filter({hasText: 'dbo.Customer'}).first(), nodes.filter({hasText: 'dbo.SalesOrder'}).first()], {pad: 50, ms: 700, max: 1.8});
  d.mark('probe-plan');
  await n19c.done;
  await d.unfocus({ms: 300});
  await d.click(plan.getByRole('button', {name: 'Close', exact: true}), {after: 200});

  const n20 = line('n20');
  await d.unfocus({ms: 400});
  await n20.at('give them a form');
  await pane('Form builder');
  const formTable = side.getByRole('combobox', {name: 'Table', exact: true}).first();
  await formTable.waitFor({timeout: 20000});
  await n20.at('pick the Sales');
  await pick(formTable, {label: 'Sales Order'}, 800);
  await side.getByText(/Choose a table to start a form/i).waitFor({state: 'detached', timeout: 15000});
  await park(d);
  d.mark('probe-form');
  await n20.done;
  const n21 = line('n21');
  const title = side.getByLabel(/^(Form )?title$/i).first();
  if (await title.count()) {
    await d.click(title, {after: 100, sfx: false});
    await d.page.keyboard.press('ControlOrMeta+A');
    await d.page.keyboard.type('Order desk', {delay: 60});
  }
  await n21.at('save it');
  await d.click(side.getByRole('button', {name: 'Save', exact: true}), {after: 400});
  await d.click(side.getByRole('button', {name: 'Run form'}), {after: 600});
  const runner = side.getByRole('toolbar', {name: 'Record navigation'});
  await runner.waitFor({timeout: 15000});
  await side.getByRole('status', {name: 'Record position'}).filter({hasText: 'Record 1 of 60'}).waitFor({timeout: 15000});
  const lineRegion = side.getByRole('region', {name: 'Order Line'}).last();
  for (const l of lines) await lineRegion.getByRole('cell', {name: l.n, exact: true}).waitFor({timeout: 15000});
  await park(d);
  await d.frame([side.getByRole('heading', {name: 'Order desk'}).last(), side.getByRole('combobox', {name: /^Customer/}).last()], {pad: 30, ms: 500, max: 1.8});
  await n21.at('its two lines');
  await lineRegion.scrollIntoViewIfNeeded();
  await d.sleep(300);
  await d.frame([lineRegion], {pad: 30, ms: 600, max: 1.8});
  d.mark('probe-form-run');
  await n21.done;

  // ===== 5. Insight ======================================================================
  await d.click(runner.getByRole('button', {name: 'Close form'}), {after: 300});
  await d.unfocus({ms: 300});
  chapter('5 · Insight');
  const n22 = line('n22');
  await cut(async () => {
    await pane('Data');
    await tables.getByRole('link', {name: /^Sales Order/}).evaluate((a) => a.click());
    await side.waitForSelector('td[data-col-id="total"]', {timeout: 20000});
    await d.stage();
  });
  await park(d);
  await n22.at('visualize the orders');
  await d.click(side.getByRole('button', {name: 'Visualize', exact: true}).first(), {after: 400});
  const chart = side.getByRole('region', {name: 'Chart panel'});
  await chart.getByLabel('Chart table').waitFor({timeout: 10000});
  must(await chart.getByLabel('Chart table').inputValue() === 'salesOrder', 'Visualize opens Charts on Sales Order');
  await pick(chart.getByLabel('Chart dimension'), {label: 'Status'});
  await pick(chart.getByLabel('Measure operation'), 'sum');
  await pick(chart.getByLabel('Measure column'), {label: 'Total'}, 600);
  const preview = chart.locator('.bifrost-chart-preview');
  await preview.waitFor({timeout: 20000});
  await park(d, OFF_CHARTS);
  const byStatus = Object.fromEntries((await rows('SELECT Status AS s, SUM(Total) AS t FROM dbo.SalesOrder GROUP BY Status')).map((r) => [r.s, Number(r.t)]));
  must(byStatus.Shipped > byStatus.Open + byStatus.Packed && byStatus.Open < byStatus.Packed, `most of the money has shipped, the least is open (${JSON.stringify(byStatus)})`);
  await d.frame([preview], {pad: 30, ms: 600, max: 1.3});
  await n22.done;
  const n23 = line('n23');
  await chart.getByLabel('Chart name').fill(CHART);
  await d.click(chart.getByRole('button', {name: 'Save chart'}), {after: 300});
  await chart.getByText(`Saved "${CHART}".`).waitFor({timeout: 10000});
  await park(d, OFF_CHARTS);
  d.mark('probe-chart');
  await n23.at('second one');
  await cut(async () => {
    await chart.getByRole('button', {name: 'New chart'}).evaluate((b) => b.click());
    await chart.getByLabel('Chart table').selectOption('salesOrder');
    await d.sleep(300);
    await chart.getByLabel('Chart dimension').selectOption({label: 'Channel'});
    await chart.getByLabel('Measure operation').selectOption('sum');
    await chart.getByLabel('Measure column').selectOption({label: 'Total'});
    await chart.getByLabel('Chart name').fill(CHART2);
    await chart.getByRole('button', {name: 'Save chart'}).evaluate((b) => b.click());
    await chart.getByText(`Saved "${CHART2}".`).waitFor({timeout: 10000});
    await preview.waitFor({timeout: 20000});
    await d.sleep(400);
  });
  await d.frame([preview], {pad: 30, ms: 500, max: 1.3});
  await n23.done;

  const n24 = line('n24');
  await pane('Pivot');
  const pivot = side.getByRole('region', {name: 'Pivot panel'});
  await pick(pivot.getByLabel('Pivot table'), {label: 'Sales Order'});
  await n24.at('channels down');
  await pick(pivot.getByLabel('Add pivot row'), {label: 'Channel'});
  await n24.at('statuses across');
  await pick(pivot.getByLabel('Pivot columns'), {label: 'Status'});
  await n24.at('add up');
  await pick(pivot.getByLabel('Pivot value column'), {label: 'Total'});
  await pick(pivot.getByLabel('Pivot aggregate'), 'sum', 800);
  const pivotTable = pivot.locator('table').first();
  await pivotTable.waitFor({timeout: 20000});
  for (const ch of ['Web', 'Phone', 'Trade']) await pivotTable.getByText(ch, {exact: true}).first().waitFor({timeout: 15000});
  const [{t: webShipped}] = await rows(`SELECT CAST(SUM(Total) AS DECIMAL(12,2)) AS t FROM dbo.SalesOrder WHERE Channel = 'Web' AND Status = 'Shipped'`);
  must(await pivotTable.getByText(money(webShipped), {exact: true}).count() > 0, `the pivot's Web x Shipped cell is SQL's sum (${money(webShipped)})`);
  const [top] = await rows(`SELECT TOP 1 Channel AS c, CAST(SUM(Total) AS DECIMAL(12,2)) AS t FROM dbo.SalesOrder WHERE Status = 'Open' GROUP BY Channel ORDER BY SUM(Total) DESC`);
  must(top.c === TOP_OPEN.channel && money(top.t) === TOP_OPEN.total, `${TOP_OPEN.channel} holds the most open value (${JSON.stringify(top)})`);
  const topCell = pivotTable.getByText(TOP_OPEN.total, {exact: true}).first();
  await park(d);
  await d.frame([pivotTable], {pad: 30, ms: 600, max: 2.2});
  const topBox = await textBox(topCell);
  d.mark('probe-pivot');
  await n24.done;
  await d.frame([await textBox(pivotTable.getByText(TOP_OPEN.channel, {exact: true}).first()), await textBox(pivotTable.getByText('Open', {exact: true}).first()), topBox], {pad: 50, ms: 600, max: 2.6});
  await d.label(topCell, `most still open: ${TOP_OPEN.channel}`, {tone: 'good'});
  await d.say('n24b');
  await d.clearLabels();

  const n25 = line('n25');
  await cut(async () => {
    await pane('Reports');
    await side.getByRole('button', {name: 'New report'}).evaluate((b) => b.click());
    const rep = side.getByRole('form', {name: 'Report editor'});
    await rep.getByLabel('Report name').fill('Orders by status');
    await rep.getByLabel('Report table').selectOption({label: 'Sales Order'});
    for (const c of ['Order ID', 'Customer ID', 'Total']) await rep.getByRole('checkbox', {name: c, exact: true}).evaluate((b) => { if (!b.checked) b.click(); });
    await rep.getByLabel('Report group by').selectOption({label: 'Status'});
    await rep.getByRole('button', {name: 'Save report'}).evaluate((b) => b.click());
    await side.locator('.bifrost-report tbody td').first().waitFor({timeout: 20000});
    await d.stage();
  });
  const report = side.locator('.bifrost-report');
  const subtotal = report.getByText(/subtotal/i).first();
  await subtotal.waitFor({timeout: 10000});
  must(new RegExp(`Count: ${OPEN_ORDERS}\\b`).test(await subtotal.innerText()), `the Open group's subtotal counts ${OPEN_ORDERS}`);
  await park(d);
  await subtotal.scrollIntoViewIfNeeded();
  await d.sleep(300);
  await d.frame([report.locator('tbody tr').filter({hasText: /\S/}).nth(10), subtotal], {pad: 30, ms: 600, max: 1.8});
  await d.label(subtotal, `${OPEN_ORDERS} open orders`, {tone: 'good'});
  d.mark('probe-report');
  await n25.done;
  await d.clearLabels();

  const n27 = line('n27');
  await cut(async () => {
    await pane('Dashboards');
    const edit = side.getByRole('button', {name: 'Edit dashboard'});
    if (await edit.isVisible().catch(() => false)) await edit.evaluate((b) => b.click());
    const tiles = side.locator('article.bifrost-dashboard-tile');
    for (const [i, name] of [CHART, CHART2].entries()) {
      await side.getByRole('button', {name: 'Add chart'}).evaluate((b) => b.click());
      await tiles.nth(i).getByLabel(/^Saved chart for/).selectOption({label: name});
    }
    await side.getByRole('button', {name: 'Add count'}).evaluate((b) => b.click());
    await tiles.nth(2).getByLabel(/^Table for/).waitFor({timeout: 10000});
    await d.sleep(400);
    await park(d);
    await d.stage();
  });
  // A new count tile starts on the first table; it is pointed at Sales Order on camera.
  const tileEls = side.locator('article.bifrost-dashboard-tile');
  const countTile = tileEls.nth(2);
  await n27.at("I'll add a count");
  await d.frame([side.getByRole('button', {name: 'Add count'}), countTile], {pad: 30, ms: 500, max: 2.0});
  await pick(countTile.getByLabel(/^Table for/), 'salesOrder', 700);
  await countTile.getByText(/^60$/).first().waitFor({timeout: 15000});
  await cut(async () => {
    await side.getByLabel('Dashboard name').fill('Larkspur today');
    await side.getByRole('button', {name: 'Save dashboard'}).evaluate((b) => b.click());
    must(await tileEls.count() === 3, `three tiles (${await tileEls.count()})`);
    const viewBtn = side.getByRole('button', {name: 'View dashboard'});
    if (await viewBtn.isVisible().catch(() => false)) await viewBtn.evaluate((b) => b.click());
    await tileEls.nth(1).locator('.recharts-bar-rectangle').first().waitFor({timeout: 20000});
    await d.sleep(600);
    await park(d);
    await d.stage();
  });
  must(/Sales Order/.test(await tileEls.nth(2).innerText()), 'the count tile counts Sales Order');
  await d.frame([tileEls.nth(0), tileEls.nth(1), tileEls.nth(2)], {pad: 30, ms: 600, max: 2.2});
  d.mark('dash');
  await n27.done;
  // A click on a mark filters the dashboard's other tiles.
  const n27b = line('n27b');
  const bars = tileEls.nth(0).locator('.recharts-bar-rectangle');
  await n27b.at('click on the Open');
  await d.click(bars.nth(0), {after: 200});
  await side.getByRole('region', {name: 'Dashboard filters'}).getByText('Status: Open').first().waitFor({timeout: 10000});
  await tileEls.nth(2).getByText(new RegExp(`^${OPEN_ORDERS}$`)).first().waitFor({timeout: 15000});
  await park(d);
  await d.label(tileEls.nth(2).getByText(new RegExp(`^${OPEN_ORDERS}$`)).first(), 'filtered by the click', {tone: 'good'});
  d.mark('probe-crossfilter');
  await n27b.done;
  await d.clearLabels();

  // The DBA's pane. Index health reads this database alone (Explorer's tree lists the whole server).
  const n27c = line('n27c');
  await d.unfocus({ms: 500});
  chapter('6 · Look after it');
  await n27c.at('This is every');
  await cut(async () => {
    await side.getByRole('group', {name: 'Editor pane'}).getByRole('button', {name: 'Performance', exact: true}).evaluate((b) => b.click());
    await side.getByRole('tab', {name: 'Index health', exact: true}).evaluate((b) => b.click());
    await side.getByRole('tabpanel', {name: 'Index health'}).locator('tr[data-index]').nth(3).waitFor({timeout: 30000});
    await park(d, OFF_CHARTS);
    await d.stage();
  });
  const dbaTab = (name) => side.getByRole('tab', {name, exact: true});
  await d.frame([dbaTab('Explorer'), dbaTab('Data issues'), side.getByRole('tabpanel', {name: 'Index health'}).locator('tr[data-index]').nth(3)], {pad: 30, ms: 600, max: 1.4});
  d.mark('probe-dba');
  await n27c.done;
  const n27d = line('n27d');
  await d.unfocus({ms: 300});
  await d.click(dbaTab('Advisor'), {after: 300});
  await d.click(side.getByRole('button', {name: 'Analyze', exact: true}), {after: 200});
  const suggestion = side.getByRole('button', {name: /^Preview CREATE INDEX/}).first();
  await suggestion.waitFor({timeout: 30000});
  const tradeoff = side.getByLabel('Trade-off').first();
  await park(d);
  await d.frame([tradeoff, suggestion], {pad: 40, ms: 600, max: 1.5});
  d.mark('probe-advisor');
  await n27d.done;
  const n27e = line('n27e');
  await d.unfocus({ms: 300});
  await d.click(dbaTab('Monitor'), {after: 300});
  await side.getByText('Batch requests/s').waitFor({timeout: 20000});
  await park(d);
  d.mark('probe-monitor');
  await n27e.done;
  const n27f = line('n27f');
  await d.click(dbaTab('Data issues'), {after: 300});
  const issues = side.getByRole('tabpanel', {name: 'Data issues'});
  const issueTable = issues.getByRole('combobox').first();
  const orderOption = await issueTable.locator('option').filter({hasText: /SalesOrder/}).first().getAttribute('value');
  await pick(issueTable, orderOption, 200);
  await d.click(issues.getByRole('button', {name: 'Profile', exact: true}), {after: 200});
  await d.click(issues.getByRole('button', {name: 'Profile SalesOrder'}), {after: 300});
  await issues.getByText('Empty values per column').waitFor({timeout: 20000});
  await park(d);
  await issues.locator('table').last().scrollIntoViewIfNeeded();
  await d.sleep(300);
  d.mark('probe-profile');
  await n27f.done;

  // ===== 7. A new table ==================================================================
  chapter('7 · Change it');
  const n31 = line('n31');
  await d.unfocus({ms: 300});
  await pane('SQL');
  await editor.waitFor({timeout: 10000});
  await d.click(editor, {after: 80, sfx: false});
  await d.page.keyboard.press('ControlOrMeta+A');
  await n31.at("Here's one");
  await d.page.keyboard.insertText(`CREATE TABLE dbo.Delivery (
  DeliveryId INT PRIMARY KEY,
  OrderId INT NOT NULL REFERENCES dbo.SalesOrder(OrderId),
  DeliverOn DATE NOT NULL,
  Driver NVARCHAR(40) NOT NULL,
  Signed BIT NOT NULL
);
INSERT INTO dbo.Delivery VALUES
  (1, 1, '2027-01-04', 'Morgan', 0), (2, 5, '2027-01-05', 'Priya', 0);`);
  await n31.at("I'll run that");
  await d.click(sqlRun, {after: 300});
  const reload = side.locator('.sql-console__schema-notice').getByRole('button', {name: 'Reload schema'});
  await reload.waitFor({timeout: 15000});
  await n31.at('read the schema');
  await d.click(reload, {after: 300});
  await side.getByText('Schema reloaded: 5 tables.').waitFor({timeout: 20000});
  await park(d);
  d.mark('probe-reload');
  await n31.done;
  const n31b = line('n31b');
  await pane('Data');
  const deliveryLink = tables.getByRole('link', {name: /^Delivery /});
  await deliveryLink.waitFor({timeout: 10000});
  await d.click(deliveryLink, {after: 300});
  const driver = side.getByText('Morgan', {exact: true}).first();
  await driver.waitFor({timeout: 15000});
  must(await side.getByText('Jan 4, 2027', {exact: true}).count() === 1, "the new table's date reads as a date");
  await park(d);
  await d.frame([deliveryLink, side.locator('thead th').filter({hasText: /^Signed/}).first(), side.getByText('Priya', {exact: true})], {pad: 40, ms: 600, max: 1.5});
  await d.label(deliveryLink, 'new', {tone: 'good'});
  d.mark('probe-delivery');
  await n31b.done;
  await d.clearLabels();
  const n31c = line('n31c');
  await d.unfocus({ms: 300});
  await d.click(side.getByRole('button', {name: 'Add', exact: true}), {after: 300});
  const newRow = side.getByRole('dialog');
  await newRow.getByText('New row in Delivery').waitFor({timeout: 10000});
  await n31c.at('with a list');
  await d.click(newRow.getByRole('combobox').first(), {after: 500});
  d.mark('probe-delivery-form');
  await n31c.done;
  await d.page.keyboard.press('Escape');
  await d.sleep(200);
  if (await newRow.isVisible().catch(() => false)) await newRow.getByRole('button', {name: 'Cancel'}).evaluate((b) => b.click());
  await newRow.waitFor({state: 'hidden', timeout: 5000});
  const n31d = line('n31d');
  await pane('Metadata');
  await d.click(side.getByRole('button', {name: 'New profile'}), {after: 400});
  await side.getByRole('region', {name: 'Profile editor'}).or(side.getByText('Expose to assistant')).first().waitFor({timeout: 10000});
  await n31d.at('hide a column');
  await d.click(side.getByRole('button', {name: 'Edit SalesOrder'}).or(side.getByRole('button', {name: 'Edit Sales Order'})).first(), {after: 500});
  // The column rows (Visible, Label) sit below the fold of the editor.
  await side.getByRole('textbox', {name: 'Label: SalesOrder.Channel'}).scrollIntoViewIfNeeded();
  await park(d);
  const colLabel = (c) => side.getByRole('textbox', {name: `Label: SalesOrder.${c}`});
  await d.frame([side.getByRole('switch', {name: 'Visible: SalesOrder.OrderId'}), colLabel('OrderId'), colLabel('Channel')], {pad: 90, ms: 600, max: 1.6});
  d.mark('probe-metadata');
  await n31d.done;

  // ===== 8. Trust: a SELECT-only login ==================================================
  const n28 = line('n28');
  await n28.at("So here's a second");
  await cut(async () => {
    await d.page.evaluate((u) => window.__stage.show(u, false), `${READER}/salesOrder`);
    await d.page.evaluate(() => window.__stage.unsplit());
    await d.sleep(500);
    await cf().waitForSelector('td[data-col-id="total"]', {timeout: 45000});
    await cf().getByRole('radio', {name: 'Light'}).evaluate((b) => b.click());
    await d.sleep(250);
    await d.stage();
  });
  chapter('8 · Trust');
  const note = cf().getByRole('note').filter({hasText: "Read-only: your login can't change this table."});
  await note.waitFor({timeout: 10000});
  const rStatus = cf().locator('tbody tr', {has: cf().locator(`td[data-col-id="orderId"]:text-is("${ORDER}")`)}).first().locator('td[data-col-id="status"]');
  must((await rStatus.innerText()).trim() === EDIT_TO, `the viewer login sees ${EDIT_TO}`);
  const addBtn = cf().getByRole('button', {name: 'Add'});
  must(await addBtn.isDisabled(), 'the viewer cannot add');
  must(await cf().locator('tbody input[type=checkbox], tbody [role=checkbox]').count() === 0, 'the viewer grid has no row selection');
  await d.frame([note, addBtn], {pad: 30, ms: 600, max: 2.0});
  await n28.done;
  const n29 = line('n29');
  await n29.at("there's a note");
  await d.label(note, `${st.db.readerUser} · SELECT only`, {tone: 'warn'});
  await n29.done;
  await d.clearLabels();
  const n30 = line('n30');
  await d.unfocus({ms: 300});
  await n30.at('open the SQL');
  await d.click(cf().getByRole('button', {name: 'SQL', exact: true}), {after: 300});
  const rEditor = cf().locator('.cm-content');
  await rEditor.waitFor({timeout: 10000});
  const runBtn = cf().getByRole('button', {name: /^Run/});
  await d.frame([cf().locator('.cm-line').first(), runBtn], {pad: 30, ms: 400, max: 2.2});
  await d.click(rEditor, {after: 100, sfx: false});
  await n30.at('try to set');
  await d.page.keyboard.insertText(`UPDATE dbo.SalesOrder SET Status = 'Open' WHERE OrderId = ${ORDER}`);
  await d.sleep(300);
  await d.click(runBtn, {after: 150});
  const alert = cf().getByRole('alert');
  await alert.waitFor({timeout: 15000});
  const alertText = (await alert.innerText()).replace(/\s+/g, ' ');
  must(/^Permission denied/.test(alertText) && /UPDATE permission was denied/.test(alertText), `the console's refusal leads with a plain sentence (${alertText})`);
  await park(d);
  await n30.done;
  await d.frame([await textBox(cf().locator('.cm-line').first()), await textBox(alert.getByText(/^Permission denied/).first())], {pad: 30, ms: 600, max: 2.6});
  await d.say('n30b');
  // The same console reads the order back: unchanged.
  const n30c = line('n30c');
  await d.click(rEditor, {after: 80, sfx: false});
  await d.page.keyboard.press('ControlOrMeta+A');
  await d.page.keyboard.insertText(`SELECT OrderId, Status FROM dbo.SalesOrder WHERE OrderId = ${ORDER}`);
  await d.sleep(250);
  await d.click(runBtn, {after: 150});
  const result = cf().locator('td:visible').filter({hasText: new RegExp(`^${EDIT_TO}$`)}).first();
  await result.waitFor({timeout: 15000});
  const [still] = await rows(`SELECT Status AS s FROM dbo.SalesOrder WHERE OrderId = ${ORDER}`);
  must(still.s === EDIT_TO, `the refused UPDATE changed nothing (${still.s})`);
  await park(d);
  await d.frame([await textBox(cf().locator('.cm-line').first()), result], {pad: 30, ms: 600, max: 2.4});
  await d.label(result, `order ${ORDER} unchanged`, {tone: 'good'});
  await n30c.done;
  await d.hold('proof', 600);
  const n32 = {done: d.say('n32', {wait: false, breathMs: 0})};
  await d.clearLabels();
  await d.unfocus({ms: 1600});
  await n32.done;
  await d.hold('payoff', 500);
  d.mark('tagline');
}

async function waitStatus(side, id, v) {
  await side.waitForFunction(([i, s]) => {
    const tr = [...document.querySelectorAll('tbody tr')].find((r) => r.querySelector('td[data-col-id="orderId"]')?.textContent.trim() === String(i));
    return tr?.querySelector('td[data-col-id="status"]')?.textContent.trim() === s;
  }, [id, v], {timeout: 15000});
}

// The pointer rests out of the way: the bottom-right corner, or OFF_CHARTS (beside
// a pane's heading) where a chart fills that corner and a resting pointer opens its tooltip.
const OFF_CHARTS = {x: 0.6, y: 0.145};
async function park(d, at) {
  const vp = d.page.viewportSize();
  await d.moveTo(at ? vp.width * at.x : vp.width - 40, at ? vp.height * at.y : vp.height - 40, {ms: 250});
  await d.hideCursor();
}

async function waitSide(d, ok = () => true) {
  for (let i = 0; i < 300; i++) {
    const f = sideFrame(d);
    if (f && ok(f)) return f;
    await d.sleep(100);
  }
  throw new Error('take: side frame never loaded');
}
