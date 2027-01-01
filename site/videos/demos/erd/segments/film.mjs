// erd: a parcel came back; which tables lead from the return to an address?
//
// The diagram is the app's own, drawn from the database's keys. The path it
// shows is then written as a query, and the answer is SQL Server's.
import {desktopSetup, desktopTake, openOn} from '../../../stage/desktop-take.mjs';

export const setup = desktopSetup;

const PATH = `SELECT c.name, a.street, a.city
FROM returns r
JOIN order_items i ON i.id = r.order_item_id
JOIN orders o ON o.id = i.order_id
JOIN customers c ON c.id = o.customer_id
JOIN addresses a ON a.customer_id = c.id
WHERE r.id = 1;`;

export default async function run(d) {
  const {side, line, pane, pick, cut, sql, must} = desktopTake(d, import.meta.url);
  const card = (name) => side.locator('.erd-table-node').filter({has: side.locator('strong', {hasText: new RegExp(`^${name}$`)})});
  const cards = async () => (await side.locator('.erd-table-node strong').allInnerTexts()).sort();
  const hops = side.getByLabel('N-hop neighbors');
  const setHops = async (n, brings) => {
    const b = await d.box(hops);
    await d.moveTo(b.x + b.width - 24, b.y + b.height / 2, {ms: 250});
    d.sfx('click');
    await hops.fill(String(n));
    await card(brings).waitFor({timeout: 10000});
    await d.sleep(500);
  };

  // --- 1. A return, and no address --------------------------------------------------------------
  const row = side.locator('table:has(td[data-col-id]) tbody tr').first();
  await row.waitFor({timeout: 30000});
  must(/^1\b/.test((await row.innerText()).trim()) && /The burner arrived dented/.test(await row.innerText()), 'return 1 says what is wrong');
  const n1 = line('n1');
  // Opens close on the one return and moves out to the whole Returns screen.
  await (await openOn(d, row)).done;
  await n1.at('order item');
  await d.frame([row.locator('td[data-col-id]').first(), row.getByText('The burner arrived dented').first()], {pad: 60, ms: 700, max: 1.7});
  await n1.done;

  // --- 2. The whole diagram ---------------------------------------------------------------------
  const tables = Number((await sql('SELECT COUNT(*) FROM sys.tables'))[0][0]);
  must(tables === 15, `fifteen tables (${tables})`);
  const n2 = line('n2');
  await d.unfocus({ms: 300});
  await n2.at('ER diagram');
  await pane('ER diagram');
  await card('Returns').waitFor({timeout: 20000});
  await d.hideCursor();
  must((await cards()).length === 14, `fourteen cards (${await cards()})`);
  await n2.done;
  await line('n2b').done;

  // --- 3. One step away -------------------------------------------------------------------------
  const n3 = line('n3');
  await n3.at('Table');
  await pick(side.locator('.erd-toolbar select').first(), {label: 'Returns'});
  await n3.at('N-hop');
  await setHops(1, 'Order Items');
  must(JSON.stringify(await cards()) === '["Order Items","Returns"]', `one step from Returns (${await cards()})`);
  await d.hideCursor();
  await n3.done;
  const n3b = line('n3b');
  await d.frame([card('Returns'), card('Order Items')], {pad: 120, ms: 600, max: 2});
  await n3b.done;
  await d.unfocus({ms: 300});

  // --- 4. Two, three, four ----------------------------------------------------------------------
  for (const [n, brings, id] of [[2, 'Orders', 'n4'], [3, 'Customers', 'n4b'], [4, 'Addresses', 'n4c']]) {
    must(!(await cards()).includes(brings), `${brings} is not there before step ${n}`);
    await setHops(n, brings);
    const said = line(id);
    await d.label(card(brings), `${n} steps away`, {tone: 'good', only: true});
    await said.done;
  }
  await d.clearLabels();
  await d.hideCursor();

  // --- 5. The route, card by card ---------------------------------------------------------------
  const route = ['Returns', 'Order Items', 'Orders', 'Customers', 'Addresses'];
  const n5 = line('n5');
  for (const [i, words] of ['the return', 'the order item', 'the order,', 'the customer', 'the address'].entries()) {
    await n5.at(words);
    await d.label(card(route[i]), String(i + 1), {tone: 'good'});
  }
  await n5.done;

  // --- 6. Every line on it is a declared key ----------------------------------------------------
  const keys = await sql(`SELECT OBJECT_NAME(parent_object_id) + '>' + OBJECT_NAME(referenced_object_id) FROM sys.foreign_keys`);
  for (const key of ['returns>order_items', 'order_items>orders', 'orders>customers', 'addresses>customers']) {
    must(keys.some(([k]) => k === key), `${key} is a declared foreign key`);
  }
  await line('n6').done;
  await d.clearLabels();

  // --- 7. The route as a query ------------------------------------------------------------------
  await cut(async () => {
    await side.getByRole('group', {name: 'Editor pane'}).getByRole('button', {name: 'SQL', exact: true}).evaluate((b) => b.click());
    await side.locator('.sql-console .cm-content').evaluate((e) => e.focus());
    await d.page.keyboard.insertText(PATH);
  });
  const n7 = line('n7');
  await n7.at('runs it');
  await d.page.keyboard.press('Control+Enter');
  const results = side.locator('.sql-console__results');
  await results.getByText(/Statement 1 · 1 row/).waitFor({timeout: 20000});
  must(/Ben Ortiz\s+9 Harbor Street\s+Boston/.test(await results.innerText()), 'the answer is Ben Ortiz, 9 Harbor Street, Boston');
  await n7.done;
  const n7b = line('n7b');
  await d.frame([results.getByText('Ben Ortiz'), results.getByText('Boston')], {pad: 120, ms: 700, max: 1.8});
  await n7b.done;
  await d.hold('the address', 700);
  d.mark('tagline');
}
