// sql-editor: "who are the best customers?", answered in the desktop app's
// SQL editor on the quickstart's four tables.
//
// The query is typed on camera with the editor's own suggestions; the totals,
// the file, the error and the plan are what the app really gave.
import {desktopSetup, desktopTake, openOn} from '../../../stage/desktop-take.mjs';

export const setup = desktopSetup;

export default async function run(d) {
  const {side, line, cut, pick, pane, download, must} = desktopTake(d, import.meta.url);
  const con = side.locator('.sql-console');
  const editor = con.locator('.cm-content');
  const results = con.locator('.sql-console__results');
  const offers = side.locator('.cm-tooltip-autocomplete li');

  // --- 1. Four tables ---------------------------------------------------------------------------
  await side.locator('table:has(td[data-col-id]) tbody tr').first().waitFor({timeout: 30000});
  const n1 = line('n1');
  await (await openOn(d, side.locator('table:has(td[data-col-id]) tbody tr').first())).done;
  await n1.done;

  // --- 2. The SQL pane --------------------------------------------------------------------------
  const n2 = line('n2');
  await n2.at('SQL.');
  await pane('SQL');
  await editor.waitFor({timeout: 20000});
  await n2.done;

  // --- 3. Suggestions, taken with Enter ---------------------------------------------------------
  const text = async () => (await editor.locator('.cm-line').allInnerTexts()).join('\n');
  const upper = async () => {
    const b = await d.box(editor);
    await d.frame([{x: b.x, y: b.y, width: 620, height: 250}], {pad: 10, ms: 700, max: 2});
  };
  const take = async (name) => {
    await offers.filter({hasText: new RegExp(`^${name}$`)}).first().waitFor({timeout: 10000});
    for (let i = 0; i < 6; i++) {
      if ((await side.locator('.cm-tooltip-autocomplete li[aria-selected=true]').innerText()).trim() === name) break;
      await d.page.keyboard.press('ArrowDown');
      await d.sleep(250);
    }
    await d.sleep(300); // the editor takes no Enter for a list that opened just now
  };
  const n3 = line('n3');
  await d.click(editor, {after: 100});
  await d.hideCursor();
  await upper();
  await d.page.keyboard.insertText('SELECT c.name, SUM(p.price * i.quantity) AS total\nFROM customers c\n');
  await d.page.keyboard.type('JOIN ord', {delay: 90});
  await take('orders');
  await n3.done;
  await d.page.keyboard.press('Enter');
  const n3b = line('n3b');
  await d.page.keyboard.type(' o ON o.', {delay: 70});
  await take('customer_id');
  const columns = (await offers.allInnerTexts()).map((t) => t.trim());
  must(columns.join() === 'customer_id,id,region,status', `o. lists the four columns of orders (${columns})`);
  await n3b.done;
  await d.page.keyboard.press('Enter');
  await d.sleep(200);
  must(/JOIN orders o ON o\.customer_id$/.test(await text()), `both suggestions are in the query (${await text()})`);
  await d.page.keyboard.type(' = c.id', {delay: 60});
  const n3c = line('n3c');
  await n3c.at('memory');
  await cut(() => d.page.keyboard.insertText('\nJOIN order_items i ON i.order_id = o.id\nJOIN product p ON p.id = i.product_id\nGROUP BY c.id, c.name\nORDER BY total DESC;'));
  await upper();
  await n3c.done;

  // --- 4. A table that isn't there --------------------------------------------------------------
  const n4 = line('n4');
  await d.unfocus({ms: 300});
  await n4.at('Run');
  await d.click(con.getByRole('button', {name: /^Run \(/}), {after: 100});
  const message = results.getByText('The database has no table or view by that name.').first();
  await message.waitFor({timeout: 20000});
  await d.hideCursor();
  await n4.done;
  const n4b = line('n4b');
  await d.frame([results], {pad: 40, ms: 600, max: 1.6});
  await n4b.done;
  const n4c = line('n4c');
  await upper();
  await editor.evaluate((e) => e.focus());
  await d.page.keyboard.press('Control+Home');
  for (let i = 0; i < 4; i++) await d.page.keyboard.press('ArrowDown');
  for (let i = 0; i < 'JOIN product'.length; i++) await d.page.keyboard.press('ArrowRight');
  await n4c.at('adds');
  await d.page.keyboard.type('s', {delay: 60});
  await d.page.keyboard.press('Escape');
  must(/JOIN products p ON/.test(await text()), `the name is put right (${await text()})`);
  await n4c.done;

  // --- 5. The plan, before anything runs --------------------------------------------------------
  const n5 = line('n5');
  await d.unfocus({ms: 300});
  await n5.at('Explain');
  await d.click(con.getByRole('button', {name: 'Explain', exact: true}), {after: 200});
  const plan = side.getByRole('dialog', {name: /Estimated plan/});
  await plan.locator('.react-flow__node').nth(2).waitFor({timeout: 20000});
  await d.hideCursor();
  await n5.done;
  const n5b = line('n5b');
  const summary = plan.getByText(/operators · cost/).first();
  must(/· 3 rows/.test(await summary.innerText()), `the plan expects 3 rows (${await summary.innerText()})`);
  await d.label(summary, 'expects 3 rows', {tone: 'info', side: 'bottom'});
  await n5b.done;
  await d.clearLabels();
  await d.unfocus({ms: 200});
  await d.click(plan.getByRole('button', {name: 'Close', exact: true}), {after: 200});

  // --- 6. The answer ----------------------------------------------------------------------------
  const n6 = line('n6');
  await d.click(con.getByRole('button', {name: /^Run \(/}), {after: 100});
  const totals = /Ben Ortiz 442\.50 Ada Park 377\.50 Chloe Webb 32\.00/;
  let answer = '';
  for (let i = 0; i < 100 && !totals.test(answer); i++) { await d.sleep(150); answer = (await results.innerText()).replace(/\s+/g, ' '); }
  must(totals.test(answer), `the three totals (${answer})`);
  await d.hideCursor();
  await n6.done;
  const n6b = line('n6b');
  const r = await d.box(results);
  const best = await d.box(results.getByText('442.50').first()); // names on the left, totals halfway across: both in the picture
  await d.frame([{x: r.x, y: r.y, width: best.x + best.width + 160 - r.x, height: Math.min(r.height, 260)}], {pad: 20, ms: 700, max: 1.9});
  await d.label(results.getByText('442.50').first(), 'best customer', {tone: 'good', side: 'right'});
  await n6b.done;
  await d.clearLabels();

  // --- 7. For the books -------------------------------------------------------------------------
  const n7 = line('n7');
  await d.unfocus({ms: 300});
  await n7.at('Export CSV');
  const file = await download(results.getByRole('button', {name: 'Export CSV'}).first());
  const rows = file.text.trim().split(/\r?\n/).slice(1);
  must(rows.join() === 'Ben Ortiz,442.50,Ada Park,377.50,Chloe Webb,32.00', `the file holds the exact amounts (${file.text})`);
  await n7.done;
  const n7b = line('n7b');
  await d.badge(file.name, rows.join('  ·  '));
  await n7b.done;
  await d.unbadge();
  await d.hold('the three totals', 500);
  d.mark('tagline');
}
