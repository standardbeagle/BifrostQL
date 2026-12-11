// Chapter 2: the sidebar, the grid and the forms.
//   H-24  two tables named Customer (dbo, sales): two identical sidebar entries
//   H-27  Add left out a natural key, so the insert always failed
//   H-26  "Customer Id" for Customer ID
//   H-54  a PostgreSQL enum column taken as free text
//   H-29  real dates 0001-01-01 and 1970-01-01 shown as "unset"
import {open, must} from './lib.mjs';

export default async function run(d) {
  const t = await open(d);
  const {S} = t;
  await t.sql('postgres', 'DELETE FROM sales_order WHERE order_id > 200;');

  await t.board(['H-24', 'H-27', 'H-26', 'H-54', 'H-29'], {cover: false});
  await d.say('c2');

  // --- H-24: same-named tables (wipe) -------------------------------------------------
  const search = () => S().getByRole('searchbox', {name: 'Search tables'});
  const customers = () => S().getByRole('navigation', {name: 'Tables'}).getByRole('link', {name: /^Customer/});
  await t.show(t.url('before', 'sqlserver', '/'), 'nav a', {build: 'before'});
  const h24a = d.say('h24a', {wait: false});
  await t.finding('H-24 · P1', 'Two tables named Customer, two identical sidebar entries');
  await d.type(search(), 'customer');
  await customers().first().waitFor({timeout: 10000});
  const before = await customers().allInnerTexts();
  must(before.length === 2 && before.every((l) => !/\(/.test(l)), `before: two Customer entries, no schema (${before.join(' | ')})`);
  const [{n: custTables}] = await t.rows('sqlserver', "SELECT COUNT(*) AS n FROM sys.tables WHERE name = N'Customer'");
  must(custTables === '2', `sqlcmd: two Customer tables (${custTables})`);
  await d.frame([search(), customers().first(), customers().nth(1)], {pad: 90, ms: 600, max: 1.4});
  await d.label(customers().first(), 'dbo or sales?', {tone: 'bad'});
  await d.label(customers().nth(1), 'dbo or sales?', {tone: 'bad'});
  await h24a;
  await d.clearLabels();
  await d.unfocus({ms: 0});
  const shot24 = await d.snapshot();
  await t.cut(async () => {
    await t.load(t.url('after', 'sqlserver', '/'), 'nav a');
    await search().fill('customer');
    await customers().first().waitFor({timeout: 10000});
    await d.sleep(500);
  }, {build: 'after'});
  const after = await customers().allInnerTexts();
  must(after.some((l) => /^Customer \(dbo\)/.test(l)) && after.some((l) => /^Customer \(sales\)/.test(l)), `after: both Customers named by schema (${after.join(' | ')})`);
  const h24b = d.say('h24b', {wait: false});
  await d.wipe(shot24, {labels: ['BEFORE', 'AFTER'], ms: 1800});
  await d.uncompare();
  await d.frame([search(), customers().first(), customers().nth(1)], {pad: 90, ms: 600, max: 1.4});
  await t.cause('H-24', 'Cause: names without schemas', 'the sidebar labelled a table by its name alone');
  await h24b;
  await d.unfocus({ms: 300});

  // --- H-27 / H-26 / H-54: Add a sales order on PostgreSQL ------------------------------
  const dlg = () => S().getByRole('dialog');
  const openAdd = async () => {
    await d.click(S().getByRole('button', {name: 'Add', exact: true}), {after: 400});
    await dlg().waitFor({timeout: 10000});
  };
  const pickCustomer = async () => {
    await d.click(dlg().getByRole('combobox', {name: /^Customer I[dD]/}), {after: 300});
    await d.click(S().getByRole('option', {name: 'Customer 10'}), {after: 200});
  };
  await t.show(t.url('before', 'postgres', '/sales_order'), 'td[data-col-id]', {build: 'before'});
  const h27a = d.say('h27a', {wait: false});
  await t.finding('H-27 · P1', 'Add cannot insert a row whose key is not generated');
  await d.sleep(1800);
  await d.unbadge(); // the finding clears before the labels land
  await openAdd();
  must(await dlg().getByRole('spinbutton', {name: /Order I[dD]/}).count() === 0, 'before: no Order ID field');
  const cust = dlg().getByText(/^Customer Id/).first();
  must(await cust.count() === 1, 'before: the form says Customer Id');
  await d.frame([dlg()], {pad: 20, ms: 600, max: 1.3});
  await d.label(dlg().getByRole('heading'), 'H-27 · no Order ID field', {tone: 'bad'});
  await d.label(cust, 'H-26 · casing: "Id"', {tone: 'warn'});
  await d.label(dlg().getByRole('textbox', {name: /^Status/}), 'H-54 · enum as free text', {tone: 'warn'});
  await h27a;
  await d.clearLabels();
  const h27b = d.say('h27b', {wait: false});
  await pickCustomer();
  await dlg().getByRole('textbox', {name: /^Order Date/}).fill('2026-12-10');
  await d.type(dlg().getByRole('textbox', {name: /^Status/}), 'open');
  await d.click(dlg().getByRole('button', {name: 'Create'}), {after: 600});
  const refusal = dlg().getByText(/order_id' is invalid/);
  await refusal.waitFor({timeout: 10000});
  await d.label(refusal, 'no Order ID to send', {tone: 'bad'});
  await h27b;
  await d.sleep(500);
  await d.clearLabels();
  await d.unfocus({ms: 0});

  await t.cut(async () => {
    await d.page.keyboard.press('Escape');
    await t.load(t.url('after', 'postgres', '/sales_order'), 'td[data-col-id]');
  }, {build: 'after'});
  const h27c = d.say('h27c', {wait: false});
  await openAdd();
  const oid = dlg().getByRole('spinbutton', {name: /^Order ID/});
  await d.frame([dlg()], {pad: 20, ms: 600, max: 1.3});
  await d.label(oid, 'the key', {tone: 'good'});
  await d.type(oid, '201');
  await d.clearLabels();
  await pickCustomer();
  await d.label(dlg().getByText(/^Customer ID/).first(), 'ID', {tone: 'good'});
  await dlg().getByRole('textbox', {name: /^Order Date/}).fill('2026-12-10');
  await h27c;
  await d.clearLabels();
  const h27c2 = d.say('h27c2', {wait: false});
  await d.click(dlg().getByRole('combobox', {name: /^Status/}), {after: 400});
  const options = await S().getByRole('option').allInnerTexts();
  must(options.join('|') === 'open|packed|shipped', `after: the enum's values (${options.join('|')})`);
  await d.label(S().getByRole('listbox'), 'the enum\'s values', {tone: 'good'});
  await d.sleep(900);
  await d.click(S().getByRole('option', {name: 'shipped'}), {after: 300});
  await h27c2;
  await d.clearLabels();
  const h27d = d.say('h27d', {wait: false});
  await d.click(dlg().getByRole('button', {name: 'Create'}), {after: 600});
  await dlg().waitFor({state: 'detached', timeout: 15000});
  await d.unfocus({ms: 300});
  const p = await t.proof('postgres', 'SELECT order_id, customer_id, status\n  FROM sales_order WHERE order_id = 201', {column: 'status', label: 'order 201'});
  must(p.rows?.[0]?.order_id === '201' && p.rows[0].status === 'shipped', `after: psql has order 201 (${JSON.stringify(p.rows)})`);
  await d.frame([d.cf().locator('#req'), d.cf().getByTestId('hero')], {pad: 30, ms: 600, max: 1.5});
  await t.cause(['H-27', 'H-26', 'H-54'], 'Cause: natural keys were read-only', 'labels title-cased ID; enum values were never read');
  await h27d;
  await d.unfocus({ms: 300});
  await t.sql('postgres', 'DELETE FROM sales_order WHERE order_id > 200;');

  // --- H-29: real dates shown as "unset" (wipe) ------------------------------------------
  const due = (i) => S().locator('td[data-col-id="dueDate"]').nth(i);
  const dueHead = () => S().locator('thead th', {hasText: 'Due Date'});
  const showDue = async (build) => {
    await d.page.evaluate(() => window.__stage.solo());
    await t.load(t.url(build, 'sqlserver', '/note'), 'td[data-col-id="dueDate"]');
    await due(6).scrollIntoViewIfNeeded();
    await d.sleep(300);
    await d.stage();
  };
  const h29a = d.say('h29a', {wait: false});
  await t.cut(() => showDue('before'), {build: 'before'});
  must((await due(4).innerText()).trim() === 'unset' && (await due(6).innerText()).trim() === 'unset', 'before: both dates read unset');
  const stored = (await t.rows('sqlserver', 'SELECT NoteId, CONVERT(varchar(10), DueDate, 23) AS due FROM dbo.Note WHERE NoteId IN (5, 7) ORDER BY NoteId')).map((r) => r.due);
  must(stored.join('|') === '0001-01-01|1970-01-01', `sqlcmd: the stored dates (${stored.join('|')})`);
  await t.finding('H-29 · P1', 'Real dates 0001-01-01 and 1970-01-01 shown as "unset"');
  await d.frame([due(4), due(6), dueHead()], {pad: 60, ms: 600, max: 1.5});
  await d.label(due(4), 'unset?', {tone: 'bad'});
  await d.label(due(6), 'unset?', {tone: 'bad'});
  await d.unfocus({ms: 300});
  await d.clearLabels();
  const shot29 = await d.snapshot();
  await h29a;
  const h29a2 = d.say('h29a2', {wait: false});
  const p29 = await t.proof('sqlserver', 'SELECT NoteId, CONVERT(varchar(10), DueDate, 23) AS due\n  FROM dbo.Note WHERE NoteId IN (5, 7) ORDER BY NoteId', {column: 'due', label: 'note 5 due'});
  must(p29.rows?.map((r) => r.due).join('|') === '0001-01-01|1970-01-01', `sqlcmd on screen: the stored dates (${JSON.stringify(p29.rows)})`);
  await d.frame([d.cf().locator('#req'), d.cf().locator('#res')], {pad: 30, ms: 600, max: 1.6});
  await h29a2;
  await d.unfocus({ms: 300});
  await t.cut(() => showDue('after'), {build: 'after'});
  must(/1970/.test(await due(6).innerText()), `after: 1970-01-01 shows (${await due(6).innerText()})`);
  const h29b = d.say('h29b', {wait: false});
  await d.wipe(shot29, {labels: ['BEFORE', 'AFTER'], ms: 1800});
  await d.uncompare();
  await d.frame([due(4), due(6), dueHead()], {pad: 60, ms: 600, max: 1.5});
  await d.label(due(4), '0001-01-01', {tone: 'good'});
  await d.label(due(6), '1970-01-01', {tone: 'good'});
  await t.cause('H-29', 'Cause: real dates taken for placeholders', 'a display rule showed 0001-01-01 and 1970-01-01 as unset');
  await h29b;
  await d.clearLabels();
  await d.unfocus({ms: 300});
  await d.unpill();
  d.mark('end');
}
