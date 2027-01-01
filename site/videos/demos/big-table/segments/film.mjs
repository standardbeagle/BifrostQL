// big-table: 5,000 orders, and Sam wants the big ones that are still open.
//
// Filters, a sort, a group, an edit and an export on one grid. The counts said
// are read off the grid's pager and checked against SQL Server.
import {desktopSetup, desktopTake, openOn} from '../../../stage/desktop-take.mjs';

export const setup = desktopSetup;

export default async function run(d) {
  const {side, line, pick, sql, download, must} = desktopTake(d, import.meta.url);
  const grid = side.getByRole('grid');
  const pager = side.getByText(/^Page \d+ of [\d,]+ · /);
  const chips = side.getByRole('list', {name: 'Active filters'});
  const first = grid.locator('tbody tr[data-row-id]').first();
  const until = async (read, ok, what) => {
    let seen;
    for (let i = 0; i < 80; i++) { seen = await read().catch((e) => e.message); if (ok(seen)) return seen; await d.sleep(150); }
    must(false, `${what} (reads: ${String(seen).slice(0, 200)})`);
  };
  const rows = (n) => until(() => pager.innerText(), (t) => t.includes(`· ${n.toLocaleString('en-US')} rows`), `the pager says ${n} rows`);
  const scalar = async (query) => Number((await sql(query))[0][0]);
  const choose = async (box, name) => {
    await d.click(box, {after: 200});
    await d.click(side.getByRole('option', {name, exact: true}), {after: 300});
  };
  const openFilter = async (column) => {
    await d.click(grid.getByRole('button', {name: `${column} column actions`}), {after: 200});
    const item = side.getByRole('menuitem', {name: 'Filter'});
    const b = await d.box(item);
    await d.moveTo(b.x + b.width / 2, b.y + b.height / 2, {ms: 250});
    // The pointer opens the submenu by itself; the arrow key does when it has not.
    const operator = side.getByRole('combobox', {name: 'Filter operator'});
    await operator.waitFor({timeout: 1200}).catch(() => item.press('ArrowRight'));
    await operator.waitFor({timeout: 5000});
  };
  const value = side.getByRole('textbox', {name: 'Filter value'}).or(side.getByRole('spinbutton', {name: 'Filter value'}));
  const closeMenu = async () => { for (let i = 0; i < 3 && await side.getByRole('menu').count(); i++) { await d.page.keyboard.press('Escape'); await d.sleep(150); } };

  // --- 1. 5,000 orders --------------------------------------------------------------------------
  await grid.waitFor({timeout: 30000});
  must(await scalar('SELECT COUNT(*) FROM customers') === 1200, '1,200 customers');
  await rows(5000);
  must(await grid.locator('tbody tr[data-row-id]').count() < 50, 'the grid shows a screenful');
  const n1 = line('n1');
  await (await openOn(d, pager)).done;
  await n1.at('page after');
  for (let i = 0; i < 2; i++) await d.click(side.getByRole('button', {name: 'Next page'}), {after: 600});
  await n1.done;
  const n1b = line('n1b');
  await d.click(side.getByRole('button', {name: 'First page'}), {after: 200});
  await n1b.done;

  // --- 2. 500 or more ---------------------------------------------------------------------------
  const big = await scalar('SELECT COUNT(*) FROM orders WHERE total >= 500');
  must(big === 2524, `2,524 orders of 500 or more (${big})`);
  const n2 = line('n2');
  await openFilter('Total');
  await d.click(side.getByRole('combobox', {name: 'Filter operator'}), {after: 200});
  await d.click(side.getByRole('option', {name: 'Greater or equal'}), {after: 300});
  if (!await value.count()) await openFilter('Total');
  await value.fill('500');
  await rows(big);
  await closeMenu();
  await n2.done;
  const n2b = line('n2b');
  await d.frame([pager], {pad: 160, ms: 600, max: 1.6});
  await n2b.done;

  // --- 3. Still open ----------------------------------------------------------------------------
  const wanted = await scalar("SELECT COUNT(*) FROM orders WHERE total >= 500 AND status = 'open'");
  must(wanted === 757, `757 of them are open (${wanted})`);
  const n3 = line('n3');
  await d.unfocus({ms: 300});
  await openFilter('Status');
  await value.fill('open');
  await rows(wanted);
  await closeMenu();
  must(await chips.locator('li').count() === 2, 'two chips above the grid');
  await n3.at('chip');
  await d.frame([chips], {pad: 120, ms: 600, max: 1.8});
  await n3.done;
  const n3b = line('n3b');
  await d.frame([pager], {pad: 160, ms: 600, max: 1.6});
  await n3b.done;

  // --- 4. The largest first ---------------------------------------------------------------------
  const top = await sql("SELECT TOP 1 id, FORMAT(total, 'N2', 'en-US') FROM orders WHERE total >= 500 AND status = 'open' ORDER BY total DESC, id");
  const n4 = line('n4');
  await d.unfocus({ms: 300});
  const heading = grid.locator('thead').getByText('Total', {exact: true}).first();
  await d.click(heading, {after: 500});
  await d.click(heading, {after: 300});
  await until(() => first.innerText(), (t) => t.includes(top[0][1]), `the largest order, ${top[0][1]}, comes first`);
  await d.hideCursor();
  await n4.done;

  // --- 5. Where to start: the same 757, by region -------------------------------------------------
  const truth = (await sql("SELECT region, COUNT(*), CAST(SUM(total) AS INT) FROM orders WHERE total >= 500 AND status = 'open' GROUP BY region ORDER BY COUNT(*) DESC")).map(([r, n, t]) => [r, Number(n), Number(t)]);
  must(truth.length === 4 && truth[0].join() === 'south,210,157779', `south is the biggest of four regions (${JSON.stringify(truth)})`);
  const groups = side.getByRole('group', {name: /^Grouped by/});
  const n5 = line('n5');
  await choose(side.getByRole('combobox', {name: 'Group grid by column'}), 'Region');
  await until(() => groups.innerText(), (t) => truth.every(([r, n]) => t.includes(r) && t.includes(String(n))), 'the four regions and their counts');
  await choose(side.getByRole('combobox', {name: 'Group sum column'}), 'Sum Total');
  await until(() => groups.innerText(), (t) => /157,779/.test(t), 'the south adds up to 157,779');
  await pick(side.getByRole('combobox', {name: 'Group order'}), 'count:desc');
  await until(() => groups.innerText(), (t) => truth.every(([r], i) => i === 0 || t.indexOf(truth[i - 1][0]) < t.indexOf(r)), 'the biggest region comes first');
  must(await chips.locator('li').count() === 2, 'both filters are still on');
  await d.hideCursor();
  await n5.done;
  const n5b = line('n5b');
  await d.frame([groups], {pad: 50, ms: 600, max: 1.5});
  await n5b.done;

  // --- 6. A note on the first order -------------------------------------------------------------
  const n6 = line('n6');
  await d.unfocus({ms: 300});
  await choose(side.getByRole('combobox', {name: 'Group grid by column'}), 'No grouping');
  await rows(wanted);
  await until(() => first.innerText(), (t) => t.includes(top[0][1]), 'the filters and the order are as they were');
  await openFilter('Region');
  await value.fill('south');
  await rows(210);
  await closeMenu();
  must(await chips.locator('li').count() === 3, 'three chips above the grid');
  const south = await sql("SELECT TOP 1 id, FORMAT(total, 'N2', 'en-US') FROM orders WHERE total >= 500 AND status = 'open' AND region = 'south' ORDER BY total DESC, id");
  await until(() => first.innerText(), (t) => t.includes(south[0][1]) && t.includes('south'), `the largest order of the south, ${south[0][1]}, comes first`);
  await n6.done;
  const n6a = line('n6a');
  await d.frame([pager], {pad: 160, ms: 600, max: 1.6});
  await n6a.done;
  const n6c = line('n6c');
  await d.unfocus({ms: 300});
  const b = await d.box(first);
  await d.moveTo(b.x + b.width / 2, b.y + b.height / 2, {ms: 300});
  await d.click(first.getByRole('button', {name: /^Edit/}), {after: 400});
  const dialog = side.getByRole('dialog').last();
  const note = dialog.getByLabel(/^Note\b/);
  await d.click(note, {after: 100});
  await note.fill('');
  await n6c.at('Call Friday');
  await d.type(note, 'Call Friday');
  await n6c.done;
  await d.click(dialog.getByRole('button', {name: 'Save', exact: true}), {after: 200});
  await dialog.waitFor({state: 'hidden', timeout: 15000});
  await until(() => first.innerText(), (t) => t.includes('Call Friday'), 'the first row shows the note');
  must((await sql(`SELECT note FROM orders WHERE id = ${Number(south[0][0])}`))[0][0] === 'Call Friday', 'the note is in the database');
  const n6b = line('n6b');
  await d.frame([first.getByText('Call Friday')], {pad: 160, ms: 500, max: 1.6});
  await n6b.done;

  // --- 7. The list as a file --------------------------------------------------------------------
  const n7 = line('n7');
  await d.unfocus({ms: 300});
  await n7.at('Export');
  await d.click(side.getByRole('button', {name: 'Export', exact: true}), {after: 300});
  const file = await download(side.getByRole('menuitem', {name: 'CSV'}));
  const lines = file.text.trimEnd().split('\r\n');
  must(lines.length === 210 + 1, `the file holds all 210 rows (${lines.length - 1})`);
  must(lines[1].includes('Call Friday'), 'the first line of the file has the note');
  await d.hideCursor();
  await n7.done;
  const n7b = line('n7b');
  await d.badge(`${file.name} · 210 rows`, lines[1]);
  await n7b.done;
  await d.unbadge();
  // Back to the customer the list starts with.
  const [[customer]] = await sql(`SELECT c.name FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.id = ${Number(south[0][0])}`);
  must(customer === 'Nadia Tanaka', `the first call goes to Nadia Tanaka (${customer})`);
  await first.evaluate((row) => { for (let e = row; e; e = e.parentElement) e.scrollLeft = 0; });
  const name = first.getByText(customer);
  await name.waitFor({timeout: 5000});
  const n7c = line('n7c');
  await d.frame([first], {pad: 120, ms: 600, max: 1.5});
  await d.label(name, 'first call', {tone: 'good', side: 'bottom'});
  await n7c.done;
  await d.hold('the first customer to call', 600);
  await d.clearLabels();
  d.mark('tagline');
}
