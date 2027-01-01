// forms-reports: Dana takes a phone order on a form; Sam prints the orders by region.
//
// The new order and its item are read back from SQL Server. The printed page
// is the app's own print output: a second window prints the saved report to PDF,
// and that page is laid over the stage when Print is clicked.
import {execFileSync} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {desktopSetup, desktopTake, openOn} from '../../../stage/desktop-take.mjs';

export const setup = desktopSetup;

const REPORT = 'Orders by region';

// The saved report as Chromium prints it: the text, and a 1280x720 picture of page 1 on a desk.
async function printed(d, appUrl) {
  // A window of its own: the recorder enlarges every page of the film's, and the report would print on two.
  const film = d.page.context();
  const plain = await film.browser().newContext({viewport: {width: 1280, height: 720}, storageState: await film.storageState()});
  const tab = await plain.newPage();
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'report-'));
  try {
    await tab.goto(appUrl);
    await tab.getByRole('button', {name: 'Reports', exact: true}).click();
    await tab.getByRole('navigation', {name: 'Saved reports'}).getByRole('button', {name: REPORT}).click();
    await tab.getByText('Total Count: 6').waitFor({timeout: 15000});
    const pdf = path.join(dir, 'report.pdf');
    await tab.pdf({path: pdf, preferCSSPageSize: true, format: 'A4', landscape: true});
    const text = execFileSync('pdftotext', ['-layout', pdf, '-'], {encoding: 'utf8'});
    execFileSync('pdftoppm', ['-png', '-r', '150', '-singlefile', pdf, path.join(dir, 'page')]);
    const page = fs.readFileSync(path.join(dir, 'page.png')).toString('base64');
    await tab.setContent(`<body style="margin:0;height:100vh;overflow:hidden;background:#5b6472"><img style="display:block;width:1180px;margin:20px auto 0;box-shadow:0 8px 40px #0008" src="data:image/png;base64,${page}">`);
    await tab.locator('img').evaluate((i) => i.decode());
    return {text, picture: 'data:image/png;base64,' + (await tab.screenshot({type: 'png'})).toString('base64')};
  } finally {
    await plain.close();
    fs.rmSync(dir, {recursive: true, force: true});
  }
}

export default async function run(d) {
  const {side, line, pick, pane, sql, must} = desktopTake(d, import.meta.url);
  const forms = side.locator('[data-pane=forms]');
  const reports = side.locator('[data-pane=reports]');
  const box = (name) => forms.getByRole('textbox', {name, exact: true});
  const reads = async (loc, pattern, what) => {
    for (let i = 0; i < 80; i++) { if (pattern.test(await loc.innerText().catch(() => ''))) return; await d.sleep(150); }
    must(false, `${what} (reads: ${(await loc.innerText()).slice(0, 400)})`);
  };
  // A related record's dropdown loads its rows on focus.
  const pickRelated = async (sel, name) => {
    await sel.focus();
    const option = sel.locator('option').filter({hasText: name});
    await option.waitFor({state: 'attached', timeout: 10000});
    await pick(sel, {label: await option.innerText()});
  };

  // --- 1. The whole grid ------------------------------------------------------------------------
  const grid = side.getByRole('grid').first();
  await reads(grid, /Ada Park/, 'the Orders grid shows its rows');
  const n1 = line('n1');
  await (await openOn(d, grid.locator('tbody tr').first())).done;
  await n1.done;

  // --- 2. A form from the table -----------------------------------------------------------------
  const n2 = line('n2');
  await n2.at('Form builder');
  await d.click(side.getByRole('button', {name: 'Form builder', exact: true}), {after: 400});
  const label = forms.getByLabel('Label for status');
  await pick(forms.getByLabel('Table'), {label: 'Orders'});
  await label.waitFor({timeout: 10000});
  await d.hideCursor();
  await n2.done;
  await line('n2b').done;

  // --- 3. Dana's words --------------------------------------------------------------------------
  const n3 = line('n3');
  await n3.at('Status');
  await d.click(label, {after: 100});
  await label.selectText();
  await d.page.keyboard.type('Order status', {delay: 38});
  await n3.at('two columns');
  await pick(forms.getByLabel('Columns'), '2');
  await d.click(forms.getByRole('button', {name: 'Save', exact: true}), {after: 200});
  await reads(forms, /Saved "Orders"/, 'the form is saved');
  await n3.at('runs the form');
  await d.click(forms.getByRole('button', {name: 'Run form'}), {after: 400});
  const runner = forms.getByRole('toolbar', {name: 'Record navigation'}).locator('..');
  const position = forms.getByRole('status', {name: 'Record position'});
  await reads(position, /Record 1 of 5/, 'the form opens on record 1 of 5');
  await n3.done;

  // --- 4. One order -----------------------------------------------------------------------------
  const items = forms.getByRole('region', {name: 'Order Items'});
  const n4 = line('n4');
  await reads(items, /Trail tent\s+1\b[\s\S]*Headlamp\s+2\b/, "the order's items are under it");
  const customer = runner.locator('select').first();
  must(/Ada Park/.test(await customer.evaluate((s) => s.options[s.selectedIndex]?.text ?? '')), 'record 1 is Ada Park');
  must(await box('Region').inputValue() === 'west' && await box('Order status').inputValue() === 'open', 'it is west and open');
  await d.hideCursor();
  await n4.at('Trail tent');
  await d.frame([items], {pad: 30, ms: 700, max: 1.5});
  await n4.done;

  // --- 5. A call comes in -----------------------------------------------------------------------
  const n5 = line('n5');
  await d.unfocus({ms: 300});
  await d.click(forms.getByRole('button', {name: 'New record'}), {after: 300});
  await pickRelated(customer, 'Chloe Webb');
  await d.type(box('Region'), 'north');
  await d.type(box('Order status'), 'open');
  await d.click(runner.getByRole('button', {name: 'Create', exact: true}).first(), {after: 300});
  await reads(position, /Record with key 6/, 'the new order is number 6');
  await n5.done;
  await line('n5b').done;
  const n5d = line('n5d');
  await d.click(items.getByRole('button', {name: 'Add Order Items'}), {after: 300});
  const create = items.getByRole('button', {name: 'Create'});
  await create.evaluate((b) => b.scrollIntoView({block: 'center', behavior: 'smooth'})); // the new line starts below the main form's footer
  await d.sleep(500);
  await pickRelated(items.locator('select').first(), 'Headlamp');
  await d.type(items.getByLabel(/^Quantity$/i), '3');
  await d.click(create, {after: 300});
  await reads(items, /Record with key \d+/, 'the new line is saved');
  await d.click(items.getByRole('button', {name: 'Close form'}), {after: 300});
  await reads(items, /Headlamp/, 'the headlamp is on the order');
  const [saved] = await sql(`SELECT c.name, o.region, o.status, p.name, i.quantity FROM orders o JOIN customers c ON c.id = o.customer_id
    JOIN order_items i ON i.order_id = o.id JOIN products p ON p.id = i.product_id WHERE o.id = 6`);
  must(JSON.stringify(saved) === JSON.stringify(['Chloe Webb', 'north', 'open', 'Headlamp', '3']), `order 6 is in the database (${JSON.stringify(saved)})`);
  await d.hideCursor();
  await n5d.done;
  const n5c = line('n5c');
  await d.badge(saved.join(' · '), 'SELECT … WHERE o.id = 6, from SQL Server');
  await n5c.done;
  await d.unbadge();

  // --- 6. Orders by region ----------------------------------------------------------------------
  const n6 = line('n6');
  await pane('Reports');
  await d.click(reports.getByRole('button', {name: 'New report'}), {after: 200});
  await reports.getByLabel('Report name').fill('');
  await d.type(reports.getByLabel('Report name'), REPORT);
  await pick(reports.getByLabel('Report table'), {label: 'Orders'});
  await n6.done;
  const n6c = line('n6c');
  for (const column of ['ID', 'Customer ID', 'Status']) {
    const check = reports.getByRole('group', {name: 'Columns'}).getByLabel(column, {exact: true});
    if (!await check.isChecked()) await d.click(check, {after: 80});
  }
  await pick(reports.getByLabel('Report group by'), {label: 'Region'});
  await d.click(reports.getByRole('button', {name: 'Save report'}), {after: 300});
  const report = reports.locator('.bifrost-reports-pane__main');
  await reads(report, /east, Subtotal Count: 2[\s\S]*north, Subtotal Count: 1[\s\S]*west, Subtotal Count: 3[\s\S]*Total Count: 6/, 'the report counts 2, 1, 3 and 6');
  await d.hideCursor();
  await n6c.done;
  const n6b = line('n6b');
  const paper = await printed(d, new URL('/', side.url()).href); // in another window, while the report is read out
  must(/Orders by region/.test(paper.text) && /Page 1 of 1/.test(paper.text) && /Chloe Webb/.test(paper.text) && /Total Count: 6/.test(paper.text) && paper.text.includes(String(new Date().getFullYear())), `the printed page holds the report (${paper.text.slice(0, 400)})`);
  await n6b.done;

  // --- 7. On paper ------------------------------------------------------------------------------
  const n7 = line('n7');
  await side.evaluate(() => { window.print = () => { window.printAsked = true; }; });
  await d.click(reports.getByRole('button', {name: 'Print', exact: true}), {after: 200});
  must(await side.evaluate(() => window.printAsked), 'Print asks the browser to print');
  await d.hideCursor();
  await n7.done;
  await d.page.evaluate((s) => window.__stage.cover(s), paper.picture);
  await line('n7b').done;

  await d.hold('the printed page', 500);
  d.mark('tagline');
}
