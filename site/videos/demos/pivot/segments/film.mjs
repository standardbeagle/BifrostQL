// pivot: "which region has the most orders still open?", answered by dragging
// three fields.
//
// One app, one table of 240 orders. Every number the narration says is read
// from the table on screen and checked against SQL Server.
import {desktopSetup, desktopTake, openOn} from '../../../stage/desktop-take.mjs';

export const setup = desktopSetup;

export default async function run(d) {
  const {side, line, pane, pick, sql, download, must} = desktopTake(d, import.meta.url);
  const panel = side.getByRole('region', {name: 'Pivot panel'});
  const control = (label) => panel.getByLabel(label, {exact: true});
  const fields = panel.getByRole('group', {name: 'Pivot fields'});
  const rowsZone = panel.getByRole('group', {name: 'Pivot rows'});
  const table = panel.locator('.bifrost-pivot-grid table');
  const cell = (region, status) => panel.getByRole('button', {name: new RegExp(`^Show rows for ${region}, ${status}`, 'i')});
  const count = async (region, status) => Number((await cell(region, status).innerText()).replace(/\D/g, ''));

  // --- 1. A list of 240 orders ------------------------------------------------------------------
  const list = side.locator('table:has(td[data-col-id])').first();
  await list.locator('tbody tr').nth(5).waitFor({timeout: 30000});
  must(/240 rows/.test(await side.locator('body').innerText()), 'the grid says 240 rows');
  const n1 = line('n1');
  await (await openOn(d, list.locator('tbody tr').first())).done;
  await n1.at('240 rows');
  for (let i = 0; i < 2; i++) await d.click(side.getByRole('button', {name: 'Next page'}), {after: 700});
  must(!/\bPage 1 of/.test(await side.locator('body').innerText()), 'the list turned its page');
  await n1.done;

  // --- 2. Pivot, Orders -------------------------------------------------------------------------
  const n2 = line('n2');
  await n2.at('opens Pivot');
  await pane('Pivot');
  await panel.waitFor();
  await pick(control('Pivot table'), {label: 'Orders'});
  await fields.getByRole('button', {name: 'Region'}).waitFor();
  await n2.done;

  // --- 3. Three drags ---------------------------------------------------------------------------
  const n3 = line('n3');
  await d.drag([fields.getByRole('button', {name: 'Region'}), rowsZone], {ms: 800});
  await n3.at('Status to');
  await d.drag([fields.getByRole('button', {name: 'Status'}), control('Pivot columns')], {ms: 800});
  await n3.at('and I.D.');
  await d.drag([fields.getByRole('button', {name: 'ID', exact: true}), control('Pivot value column')], {ms: 800});
  await cell('west', 'open').waitFor({timeout: 20000});
  await d.hideCursor();
  must(await table.locator('tbody tr').count() >= 4, 'four regions');
  await n3.done;
  const n3b = line('n3b');
  await d.frame([table], {pad: 60, ms: 700, max: 1.6});
  await n3b.done;

  // --- 4. The answer ----------------------------------------------------------------------------
  const truth = Object.fromEntries((await sql("SELECT region, COUNT(*) FROM orders WHERE status = 'open' GROUP BY region")).map(([r, n]) => [r, Number(n)]));
  must(JSON.stringify(Object.entries(truth).sort()) === JSON.stringify([['east', 22], ['north', 15], ['south', 7], ['west', 29]]), `SQL Server counts the same open orders (${JSON.stringify(truth)})`);
  for (const [region, n] of Object.entries(truth)) must(await count(region, 'open') === n, `${region} shows ${n} open orders`);
  must(/\b73\b/.test(await table.innerText()), '73 open orders in the totals');
  const n4 = line('n4');
  // From the region names to the open column: a number without its region says nothing.
  await d.frame([table.getByText('east', {exact: true}).first(), table.getByText('west', {exact: true}).first(), cell('west', 'open')], {pad: 40, ms: 700, max: 1.6});
  await n4.at('west 29');
  await d.label(cell('west', 'open'), 'most still open', {tone: 'good', side: 'bottom'});
  await n4.done;

  // --- 5. The rows behind 29 --------------------------------------------------------------------
  const n6 = line('n6');
  await n6.at('clicks');
  await d.clearLabels();
  await d.click(cell('west', 'open'), {after: 100});
  await d.unfocus({ms: 400});
  await side.getByText(/\b29 rows/).first().waitFor({timeout: 20000});
  const page = await side.locator('body').innerText();
  must(/Region equals west/.test(page) && /Status equals open/.test(page), 'the grid is filtered to west and open');
  await d.hideCursor();
  await n6.done;
  await line('n6b').done;

  // --- 6. Keep it, send it ----------------------------------------------------------------------
  const n8 = line('n8');
  await pane('Pivot');
  await cell('west', 'open').waitFor({timeout: 20000});
  await control('Pivot name').fill('');
  await d.type(control('Pivot name'), 'Orders by region and status');
  await d.click(panel.getByRole('button', {name: 'Save pivot'}), {after: 300});
  await panel.getByRole('status').filter({hasText: /saved/i}).first().waitFor({timeout: 15000});
  await n8.at('xport');
  const file = await download(panel.getByRole('button', {name: 'Export CSV'}));
  must(/west,9,29,58,96/.test(file.text) && /21,73,146,240/.test(file.text), `the file holds the table with its totals (${file.text})`);
  await d.hideCursor();
  await n8.done;
  // One line of the file itself: region, cancelled, open, shipped, total.
  await d.badge(file.text.split(/\r?\n/).find((l) => l.startsWith('west')), file.name, {mode: 'stamp', at: 'top', holdMs: 2600, sfx: false});
  const n9 = line('n9');
  await d.frame([table], {pad: 30, ms: 700, max: 1.5});
  await n9.done;
  await d.hold('the finished table with its totals', 700);

  d.mark('tagline');
}
