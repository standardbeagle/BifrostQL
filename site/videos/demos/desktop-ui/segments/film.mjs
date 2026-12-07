// desktop-ui: one continuous take on the stage's frame page, following one
// order (order 1, Ashgrove School's) through the desktop app.
//
//   1. Cold open on the editor: bifrostui was started on the Larkspur
//      database before the frame page was served (off camera; its ready
//      time is measured and shown). The headings are the metadata's labels,
//      money has two decimals and separators, each order its customer by name.
//   2. Order 1's status is edited in place and saved; a SQL console joins
//      beside the grid and reads it back from SQL Server.
//   3. Another app (the console) changes the same order; the grid's Refresh
//      reads it again (no reload).
//   4. Drill: Ashgrove School, its orders, order 1's lines. The breadcrumb
//      holds the path, naming Ashgrove School by name; one click goes back.
//   5. The query builder: two tables, the join inferred from the foreign
//      key, four columns ticked, Run: every order, with its customer.
//   6. The form builder turns the orders table into a form with the same
//      labels; Run form opens order 1 in it: its customer by name, its total
//      as money, its lines below.
//
// Everything on screen is real: the desktop UI (bifrostui --headless) runs on
// the Larkspur database; every save, refresh and Run is a real request; the
// SQL is a real query. The take throws when a claim does not hold.
import {stageClient, showMain, sideFrame, dblclick, secs} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

// The order the film follows, the status the editor gives it, and the one another app gives it.
const ORDER = 1, EDIT_TO = 'Shipped', OTHER_TO = 'Delivered';

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const UI = st.db.ui;
  const CONSOLE = `${stage.base}/console`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const rows = async (sql) => (await stage.act('sql-rows', {sql})).rows;
  const set = (c) => cf().evaluate((x) => window.consoleSet(x), c);
  const runOnce = async () => {
    const n = await cf().evaluate(() => window.consoleRuns);
    await d.click(cf().getByRole('button', {name: /^Run/}), {after: 150});
    await cf().waitForFunction((k) => window.consoleRuns === k + 1, n, {timeout: 30000});
  };

  must(st.db.name === 'Larkspur' && st.db.rows.orders === 60 && st.db.rows.lines === 150, `seeded Larkspur (${JSON.stringify(st.db)})`);
  const [o] = await rows(`SELECT o.Status AS s, o.Total AS t, c.Name AS n, c.CustomerId AS c FROM dbo.SalesOrder o JOIN dbo.Customer c ON c.CustomerId = o.CustomerId WHERE o.OrderId = ${ORDER}`);
  must(o.s !== EDIT_TO && o.s !== OTHER_TO, `order ${ORDER} starts as neither ${EDIT_TO} nor ${OTHER_TO} (${o.s})`);
  const [{k: lineCount}] = await rows(`SELECT COUNT(*) AS k FROM dbo.OrderLine WHERE OrderId = ${ORDER}`);
  // The two label rules the opening frames, each exactly as handed to the UI.
  const shown = st.db.labels.filter((l) => /^dbo\.SalesOrder\.(OrderDate|CustomerId) /.test(l));
  must(shown.length === 2, `the two order labels are in the metadata (${shown.join(' / ')})`);

  // --- 1. Cold open: the editor, open on Larkspur ------------------------------------
  // bifrostui was started on Larkspur before the frame page was served (its
  // ready time measured then); the take opens on its editor, full frame.
  const readyMs = st.db.readyMs;
  must(readyMs < 15000, `desktop UI ready in ${readyMs} ms`);
  console.log(`[take] ui ready ${readyMs} ms`);
  const side = await waitSide(d, (f) => f.url().startsWith(UI));
  await side.waitForSelector('td[data-col-id="total"]', {timeout: 30000});
  const grid = () => side.locator('table:has(td[data-col-id])').last();
  const rowBy = (col, id) => grid().locator('tbody tr', {has: side.locator(`td[data-col-id="${col}"]:text-is("${id}")`)}).first();
  const cell = (id, col) => rowBy('orderId', id).locator(`td[data-col-id="${col}"]`);
  const heads = (await side.locator('thead th').allInnerTexts()).map((h) => h.trim());
  must(heads.includes('Customer') && heads.includes('Ordered') && !heads.includes('Order Date') && !heads.includes('Customer Id'), `headings are the metadata labels (${heads.join('|')})`);
  must((await cell(ORDER, 'customerId').innerText()).trim() === o.n, `order ${ORDER}'s customer shows as ${o.n}`);
  const money = (v) => Number(v).toLocaleString('en-US', {minimumFractionDigits: 2, maximumFractionDigits: 2});
  must((await cell(ORDER, 'total').innerText()).trim() === money(o.t), `order ${ORDER}'s total reads as money (${o.t})`);
  const big = grid().locator('td[data-col-id="total"]', {hasText: ','}).first();
  must(await big.count() === 1, 'a total over 1,000 shows its thousands separator');

  // Open on motion: the camera starts moving in on the first rows with the
  // first frame, before anything else is asked of the page.
  // (A push on a box measured beforehand: d.frame on the side frame measures
  // first, which left the opening second still.)
  const gridBox = await d.box(grid());
  await d.stage();
  const pushed = d.push(gridBox, {scale: 1.12, ms: 3000});
  const stamped = d.badge(`ready in ${secs(readyMs)}`, 'Larkspur on SQL Server, open in the desktop app', {tone: 'info', mode: 'stamp', at: 'bottom', holdMs: 2200, sfx: false});
  await d.hideCursor();
  const n1 = d.say('n1', {wait: false});
  await stamped;
  await pushed;
  await n1;
  await d.unbadge();
  const n1b = d.say('n1b', {wait: false});
  await d.frame([side.locator('thead th', {hasText: 'Customer'}), side.locator('thead th', {hasText: 'Ordered'})], {pad: 50, ms: 900, max: 1.8});
  await d.badge('metadata', shown.map((l) => l.replace(/^dbo\./, '')).join('   ·   '), {tone: 'info', mode: 'stamp', at: 'bottom', holdMs: 1400, sfx: false});
  await d.unbadge();
  await d.frame([cell(ORDER, 'customerId'), rowBy('orderId', 4).locator('td[data-col-id="customerId"]')], {pad: 40, ms: 800, max: 1.8});
  await d.sleep(1300);
  await d.frame([side.locator('thead th', {hasText: 'Total'}), big], {pad: 40, ms: 800, max: 1.8});
  await n1b;

  // --- 2. Edit in place beside a SQL console; SQL reads it back ----------------------
  const readback = `SELECT Status\n  FROM dbo.SalesOrder\n WHERE OrderId = ${ORDER}`;
  const n2 = d.say('n2', {wait: false});
  await d.frame([cell(ORDER, 'orderId'), cell(ORDER, 'total'), side.locator('thead th', {hasText: 'Status'})], {pad: 40, ms: 700, max: 1.6});
  await dblclick(d, cell(ORDER, 'status'));
  await cell(ORDER, 'status').locator('input').waitFor({timeout: 5000});
  await d.page.keyboard.press('ControlOrMeta+A');
  await d.page.keyboard.type(EDIT_TO, {delay: 80});
  await d.page.keyboard.press('Enter');
  await d.sleep(150);
  const saveAll = side.getByRole('button', {name: 'Save all'});
  await d.click(saveAll, {after: 200});
  await saveAll.waitFor({state: 'detached', timeout: 15000});
  await waitStatus(side, ORDER, EDIT_TO);
  await park(d);
  // The console joins on the left, and reads the row back from SQL Server.
  await cut(async () => {
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await set({title: 'SQL Server · Larkspur', endpoint: 'sqlcmd', action: 'sql-rows', request: readback, hero: {column: 'Status', label: 'Status in SQL'}});
    await d.page.evaluate(() => window.__stage.split(undefined, 0.34));
    await d.sleep(400);
  });
  await runOnce();
  await park(d);
  const back1 = await cf().evaluate(() => window.consoleLast);
  must(back1.rows?.[0]?.Status === EDIT_TO, `the console reads ${EDIT_TO} back from SQL (${JSON.stringify(back1).slice(0, 160)})`);
  await d.frame([cf().getByTestId('hero'), cell(ORDER, 'status')], {pad: 40, ms: 700, max: 1.3});
  await n2;

  // --- 3. Another app's write to the same order, and Refresh -------------------------
  await d.unfocus({ms: 300});
  await set({title: 'SQL Server · Larkspur', endpoint: 'another app', action: 'sql-update',
    request: `UPDATE dbo.SalesOrder\n   SET Status = '${OTHER_TO}'\n WHERE OrderId = ${ORDER}`});
  const n3 = d.say('n3', {wait: false});
  await d.sleep(300);
  await runOnce();
  const [after] = await rows(`SELECT Status AS s FROM dbo.SalesOrder WHERE OrderId = ${ORDER}`);
  must(after.s === OTHER_TO, `SQL has ${OTHER_TO} (${after.s})`);
  must((await cell(ORDER, 'status').innerText()).trim() === EDIT_TO, 'the grid still shows the old value before Refresh');
  await d.frame([cell(ORDER, 'status'), cell(ORDER, 'orderId'), side.getByRole('button', {name: 'Refresh rows'})], {pad: 30, ms: 600, max: 1.5});
  await d.click(side.getByRole('button', {name: 'Refresh rows'}), {after: 200});
  await waitStatus(side, ORDER, OTHER_TO);
  await park(d);
  await d.badge(OTHER_TO, `order ${ORDER} · another app's write, after Refresh`, {tone: 'info', mode: 'stamp', at: 'bottom', holdMs: 1200});
  await n3;
  await d.unbadge();

  // --- 4. Drill, breadcrumb, back ----------------------------------------------------
  const crumbNav = () => side.getByRole('navigation', {name: 'Drill-down breadcrumb'});
  const crumbs = () => crumbNav().getByRole('button');
  const nCrumbs = (cmp) => side.waitForFunction((c) => {
    const n = document.querySelectorAll('nav[aria-label="Drill-down breadcrumb"] button').length;
    return c[0] === '>=' ? n >= c[1] : n <= c[1];
  }, cmp, {timeout: 15000});
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.solo());
    await d.sleep(400);
    // Under the cover: clicked in the page, as the sidebar may sit under its sticky search box after the split.
    await side.locator('a.plain-link[href="/customer"]').first().evaluate((a) => a.click());
    await side.waitForSelector('td[data-col-id="creditLimit"]', {timeout: 15000});
    await d.sleep(300);
  });
  const n4 = d.say('n4', {wait: false});
  const custRow = rowBy('customerId', o.c);
  must(await custRow.count() === 1, `customer ${o.c} (${o.n}) is on the first page`);
  await d.frame([custRow], {pad: 60, ms: 600, max: 1.3});
  const open = (r, join) => r.locator(`td[data-col-id="${join}"]`).getByRole('button', {name: 'Open in side column'});
  await d.click(open(custRow, 'join_salesOrder'), {after: 300});
  await park(d);
  await nCrumbs(['>=', 2]);
  await grid().locator('td[data-col-id="total"]').first().waitFor({timeout: 15000});
  await d.click(open(rowBy('orderId', ORDER), 'join_orderLine'), {after: 300});
  await nCrumbs(['>=', 3]);
  await grid().locator('td[data-col-id="qty"]').first().waitFor({timeout: 15000});
  await park(d);
  const linesShown = await grid().locator('tbody tr:has(td[data-col-id="qty"])').count();
  must(linesShown === Number(lineCount), `order ${ORDER}'s ${lineCount} lines show (${linesShown})`);
  const path = (await crumbs().allInnerTexts()).map((c) => c.replace(/\s+/g, ' ').trim());
  must(path.length === 3 && /^Customer/.test(path[0]) && /^Sales Order/.test(path[1]) && /^Order Line/.test(path[2]), `breadcrumb is customer > orders > lines (${path.join(' | ')})`);
  // The customer's crumb names the row by its label column; the order (labelled by its key) keeps #1.
  must(path[1].includes(o.n) && !path[1].includes(`#${o.c}`) && path[2].includes(`#${ORDER}`), `the breadcrumb names ${o.n} (${path.join(' | ')})`);
  await n4;
  const n4b = d.say('n4b', {wait: false});
  await d.frame([crumbNav(), grid().locator('tbody tr').last()], {pad: 30, ms: 700, max: 1.5});
  await d.sleep(600);
  await d.click(crumbs().first(), {after: 300});
  await nCrumbs(['<=', 1]);
  await park(d);
  await n4b;

  // --- 5. The query builder ----------------------------------------------------------
  await cut(async () => {
    await side.getByRole('button', {name: 'Query builder', exact: true}).evaluate((b) => b.click());
    await side.getByRole('button', {name: 'Add dbo.SalesOrder'}).waitFor({timeout: 15000});
  });
  const n5 = d.say('n5', {wait: false});
  await d.click(side.getByRole('button', {name: 'Add dbo.SalesOrder'}), {after: 250});
  await d.click(side.getByRole('button', {name: 'Add dbo.Customer'}), {after: 250});
  const join = side.getByText('dbo.SalesOrder.(CustomerId) = dbo.Customer.(CustomerId)');
  await join.waitFor({timeout: 10000});
  await park(d);
  await d.frame([join, side.locator('.qbe-table-box').first()], {pad: 30, ms: 600, max: 1.4});
  await d.sleep(500);
  await d.unfocus({ms: 300});
  const box = (t) => side.locator('.qbe-table-box', {hasText: t});
  const tick = async (t, col) => d.click(box(t).locator('li', {hasText: col}).getByRole('checkbox'), {after: 80});
  await tick('Sales Order', 'OrderId');
  await tick('Sales Order', 'Total');
  await tick('Customer', 'Name');
  await d.click(side.getByRole('button', {name: 'Run', exact: true}), {after: 200});
  const count = side.getByText(/\d+ row\(s\)/);
  await count.waitFor({timeout: 20000});
  await park(d);
  const got = Number((await count.innerText()).match(/(\d+) row/)[1]);
  must(got === st.db.rows.orders, `the join returns every order (${got})`);
  const firstName = side.locator('table').last().getByText(o.n, {exact: true}).first();
  await n5;
  const n5b = d.say('n5b', {wait: false});
  await d.frame([count, firstName], {pad: 40, ms: 700, max: 1.5});
  await n5b;
  await d.hold('payoff: sixty joined rows', 900);

  // --- 6. The form builder -----------------------------------------------------------
  await cut(async () => {
    await side.getByRole('button', {name: 'Form builder', exact: true}).evaluate((b) => b.click());
    await side.locator('select:has(option[value="dbo.SalesOrder"])').first().waitFor({timeout: 15000});
  });
  const n6 = d.say('n6', {wait: false});
  const picker = side.locator('select:has(option[value="dbo.SalesOrder"])').first();
  await d.moveTo(...(await center(d, picker)), {ms: 450});
  await d.page.evaluate(() => window.__agntStage?.press());
  d.sfx('click');
  await picker.selectOption('dbo.SalesOrder');
  await side.getByRole('button', {name: 'Run form'}).waitFor({timeout: 10000});
  await park(d);
  const label = (t) => side.getByText(new RegExp(`^${t}\\s*\\*?$`)).last();
  await label('Ordered').waitFor({timeout: 10000});
  await d.frame([label('Customer'), label('Ordered')], {pad: 90, ms: 800, max: 1.4});
  await n6;
  const n6b = d.say('n6b', {wait: false});
  await d.unfocus({ms: 300});
  await d.click(side.getByRole('button', {name: 'Run form'}), {after: 200});
  const position = side.getByText(/^1 of \d+$/);
  await position.waitFor({timeout: 15000});
  await park(d);
  const status = side.getByRole('textbox', {name: 'Status', exact: true});
  await side.waitForFunction((v) => [...document.querySelectorAll('input')].some((i) => i.value === v), OTHER_TO, {timeout: 15000});
  must(await status.inputValue() === OTHER_TO, `the form opens order ${ORDER} as ${OTHER_TO}`);
  // The foreign key reads as the customer's name, the money as the grid shows it.
  const customerField = side.getByRole('combobox', {name: 'Customer', exact: true});
  await side.waitForFunction((n) => [...document.querySelectorAll('select')].some((s) => s.selectedOptions[0]?.textContent === n), o.n, {timeout: 15000});
  must((await customerField.locator('option:checked').innerText()).trim() === o.n, `the form names order ${ORDER}'s customer ${o.n}`);
  const totalField = side.getByRole('textbox', {name: 'Total', exact: true});
  must(await totalField.inputValue() === money(o.t), `the form shows the total as money (${await totalField.inputValue()})`);
  const lineRows = side.getByRole('region', {name: 'Order Line'}).locator('tbody tr');
  await lineRows.first().waitFor({timeout: 15000});
  must(await lineRows.count() === Number(lineCount), `the form lists order ${ORDER}'s ${lineCount} lines (${await lineRows.count()})`);
  await d.frame([customerField, status, totalField], {pad: 40, ms: 900, max: 1.5});
  await d.sleep(1400);
  await d.frame([totalField, side.getByRole('region', {name: 'Order Line'})], {pad: 40, ms: 900, max: 1.4});
  await n6b;
  await d.hold('payoff: order one, as a form', 900);
  d.mark('tagline');
}

async function waitStatus(side, id, v) {
  await side.waitForFunction(([i, s]) => {
    const tr = [...document.querySelectorAll('tbody tr')].find((r) => r.querySelector('td[data-col-id="orderId"]')?.textContent.trim() === String(i));
    return tr?.querySelector('td[data-col-id="status"]')?.textContent.trim() === s;
  }, [id, v], {timeout: 15000});
}

// Park the pointer on empty space (no header tooltip under it), then hide it.
async function park(d) {
  const vp = d.page.viewportSize();
  await d.moveTo(vp.width - 40, vp.height - 40, {ms: 250});
  await d.hideCursor();
}

async function center(d, loc) {
  const b = d.onCamera ? await d.onCamera(loc) : await d.box(loc);
  return [b.x + b.width / 2, b.y + b.height / 2];
}

async function waitSide(d, ok = () => true) {
  for (let i = 0; i < 300; i++) {
    const f = sideFrame(d);
    if (f && ok(f)) return f;
    await d.sleep(100);
  }
  throw new Error('take: side frame never loaded');
}
