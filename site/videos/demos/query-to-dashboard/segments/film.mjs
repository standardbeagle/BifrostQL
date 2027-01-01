// query-to-dashboard: the question that comes back every Monday, asked once.
//
// A query becomes a chart, the chart a tile, and two clicks answer the
// question. Every number said is read off the screen and off SQL Server.
import {desktopSetup, desktopTake, openOn} from '../../../stage/desktop-take.mjs';

export const setup = desktopSetup;

export default async function run(d) {
  const {side, line, pane, pick, cut, sql, must} = desktopTake(d, import.meta.url);
  const query = side.locator('.qbe');
  const chart = side.getByRole('region', {name: 'Chart panel'});
  const board = side.locator('.bifrost-dashboard-pane');
  const tiles = board.locator('.bifrost-dashboard-tile');
  const button = (root, name) => root.getByRole('button', {name, exact: true});
  const control = (label) => chart.getByLabel(label, {exact: true});
  const reads = async (loc, pattern, what) => {
    for (let i = 0; i < 60; i++) { if (pattern.test(await loc.innerText())) return; await d.sleep(150); }
    must(false, `${what} (reads: ${(await loc.innerText()).slice(0, 300)})`);
  };
  const saveChart = async (name) => {
    await d.click(control('Chart name'), {after: 100});
    await control('Chart name').fill('');
    await d.type(control('Chart name'), name);
    await d.click(button(chart, 'Save chart'), {after: 200});
    await reads(chart, new RegExp(`Saved "${name}"`), `the chart "${name}" is saved`);
  };

  // --- 1. The question --------------------------------------------------------------------------
  const list = side.locator('table:has(td[data-col-id])').first();
  await list.locator('tbody tr').nth(5).waitFor({timeout: 30000});
  must(/240 rows/.test(await side.locator('body').innerText()), 'the grid says 240 rows');
  const n1 = line('n1');
  await (await openOn(d, list.locator('tbody tr').first())).done;
  await n1.at('Mondays');
  for (let i = 0; i < 2; i++) await d.click(side.getByRole('button', {name: 'Next page'}), {after: 700});
  await n1.done;

  // --- 2. As a query ----------------------------------------------------------------------------
  const n2 = line('n2');
  await n2.at('Query builder');
  await pane('Query builder');
  await d.click(query.getByRole('button', {name: /^Add orders$/i}), {after: 300});
  await cut(async () => { for (const c of [/^id/, /^region/, /^status/]) await query.getByRole('checkbox', {name: c}).first().evaluate((e) => { if (!e.checked) e.click(); }); });
  const status = query.getByLabel(/^status value 0$/i);
  await n2.at('types open');
  await d.click(status, {after: 100});
  await d.type(status, 'open');
  await status.blur();
  await n2.at('Run');
  await d.click(button(query, 'Run'), {after: 200});
  await reads(query, /\b73 rows\b/, 'the query returns 73 rows');
  await d.hideCursor();
  await n2.done;
  await line('n2b').done;

  // --- 3. As a chart ----------------------------------------------------------------------------
  const truth = Object.fromEntries((await sql("SELECT region, COUNT(*) FROM orders WHERE status = 'open' GROUP BY region")).map(([r, n]) => [r, Number(n)]));
  must(truth.west === 29 && Object.values(truth).reduce((a, n) => a + n, 0) === 73, `SQL Server counts 29 of 73 open orders in the west (${JSON.stringify(truth)})`);
  const n3 = line('n3');
  await d.click(button(query, 'Visualize'), {after: 400});
  await chart.waitFor();
  await n3.at('Region');
  await pick(control('Chart dimension'), 'region');
  const bars = chart.locator('.recharts-bar-rectangle');
  await bars.nth(3).waitFor({timeout: 20000});
  await d.click(button(chart, 'Data table'), {after: 300});
  await reads(chart.locator('.bifrost-chart-table'), /west\s+29\b/, 'the chart counts 29 open orders in the west');
  await d.hideCursor();
  await n3.done;
  const n3b = line('n3b');
  const figures = chart.locator('.bifrost-chart-table');
  await figures.evaluate((e) => e.scrollIntoView({behavior: 'smooth', block: 'end'}));
  await d.sleep(500);
  await d.frame([bars.nth(3), figures.getByText('west').first()], {pad: 90, ms: 600, max: 1.5});
  await d.label(figures.locator('tr', {hasText: 'west'}).first(), 'most open', {tone: 'good', side: 'right'});
  await n3b.done;
  await d.clearLabels();
  await d.unfocus({ms: 300});
  await chart.evaluate((e) => { for (let x = e; x; x = x.parentElement) x.scrollTop = 0; });
  const n3c = line('n3c');
  await saveChart('Open orders by region');
  await n3c.done;

  // --- 4. As flows ------------------------------------------------------------------------------
  await cut(async () => {
    await button(chart, 'New chart').evaluate((e) => e.click());
    await control('Chart table').selectOption({label: 'Orders'});
  });
  const n4 = line('n4');
  await n4.at('Sankey');
  await pick(control('Chart type'), 'sankey');
  await pick(control('Chart dimension'), 'region');
  await pick(control('Sankey target dimension'), 'status');
  await chart.locator('.bifrost-sankey-link').nth(11).waitFor({timeout: 20000});
  await d.hideCursor();
  await n4.done;
  const n4b = line('n4b');
  const [[all, open]] = (await sql("SELECT COUNT(*), SUM(CASE WHEN status = 'open' THEN 1 ELSE 0 END) FROM orders WHERE region = 'west'")).map((row) => row.map(Number));
  must(all === 96 && open === 29 && Math.abs(open / all - 73 / 240) < 0.01, `west has 29 open of 96, the shop's own share (${open} of ${all})`);
  await d.label(chart.locator('svg').getByText('west', {exact: true}).first(), '96 orders, 29 open', {tone: 'good', side: 'right'});
  await n4b.at('saves');
  await d.clearLabels();
  await saveChart('Region to status');
  await n4b.done;

  // --- 5. Four tiles ----------------------------------------------------------------------------
  const add = async (kind, table, saved) => {
    await d.click(button(board, `Add ${kind}`), {after: 250});
    await board.getByLabel(/^Table for /).last().selectOption({label: table});
    await d.sleep(250);
    if (saved) await board.getByLabel(/^Saved chart for /).last().selectOption({label: saved});
    await d.sleep(300);
  };
  const n5 = line('n5');
  await pane('Dashboards');
  await d.click(button(board, 'New dashboard'), {after: 200});
  await board.getByLabel('Dashboard name').fill('Monday');
  await n5.at('charts');
  await add('chart', 'Orders', 'Open orders by region');
  await add('chart', 'Orders', 'Region to status');
  await n5.done;
  const n5a = line('n5a');
  await add('count', 'Orders');
  await add('table', 'Orders');
  const count = tiles.filter({hasText: 'Orders rows'});
  await reads(count, /\b240\b/, 'the count tile says 240');
  await n5a.done;

  // --- 6. A slicer, and the finished page -------------------------------------------------------
  const n6 = line('n6');
  await n6.at('slicer');
  await add('slicer', 'Orders');
  await board.getByLabel(/^Column for /).last().selectOption('status');
  const slicer = board.getByLabel('Status', {exact: true});
  await reads(slicer, /open \(73\)/, 'the slicer counts 73 open orders');
  await n6.done;
  const n6b = line('n6b');
  await n6b.at('saves');
  await d.click(button(board, 'Save dashboard'), {after: 500});
  await n6b.at('View dashboard');
  await d.click(button(board, 'View dashboard'), {after: 500});
  must(!/Save dashboard/.test(await board.innerText()), 'the dashboard is in its view mode');
  await d.hideCursor();
  await n6b.done;

  // --- 7. Monday --------------------------------------------------------------------------------
  const n7 = line('n7');
  await n7.at('picks open');
  await pick(slicer, {label: 'open (73)'});
  await reads(count, /\b73\b/, 'the count tile drops to 73');
  await d.hideCursor();
  await n7.done;
  await line('n7b').done;

  // --- 8. And just the west ---------------------------------------------------------------------
  const region = tiles.filter({has: side.getByRole('heading', {name: 'Open orders by region', exact: true})});
  const orders = tiles.filter({hasText: 'Open full grid'});
  const n8 = line('n8');
  await n8.at('clicks');
  await d.click(region.locator('.recharts-bar-rectangle').nth(3), {after: 300});
  await reads(count, /\b29\b/, 'the count tile says 29');
  await reads(orders, /of 29 rows/, 'the table lists the 29 orders');
  must(!/\b(east|north|south)\b/i.test(await orders.locator('tbody').innerText()), 'the table lists only orders of the west');
  for (let i = 0; i < 40 && await tiles.locator('.bifrost-sankey-link').count() !== 1; i++) await d.sleep(150);
  must(await tiles.locator('.bifrost-sankey-link').count() === 1, 'the flow chart is down to west and open');
  const b = await d.box(count); // off the bar, so its tooltip closes
  await d.moveTo(b.x + b.width / 2, b.y + b.height - 12, {ms: 400});
  await d.hideCursor();
  await n8.done;
  await line('n8b').done;
  await line('n9').done;

  await d.hold('the dashboard', 500);
  d.mark('tagline');
}
