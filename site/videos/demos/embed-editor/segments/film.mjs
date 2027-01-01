// embed-editor: Priya puts the published editor package on her own app's empty
// Admin page. The install, the saved file, the reload, the price change and
// both refusals are real; the take stops when a claim does not hold.
//
//   1. Admin.tsx beside the empty Admin page.
//   2. The install, as npm answered it.
//   3. The Editor in Admin.tsx, saved: four tables.
//   4. Headlamp from 32.00 to 29.50, read back in SQL Server.
//   5. The price rule, and -1 refused by the form and by the server.
//   6. The whole page: one component.
import {split, sideFrame, showMain} from '../../../stage/take.mjs';
import {desktopTake, must, openOn} from '../../../stage/desktop-take.mjs';

export async function setup(d) {
  let side;
  for (let i = 0; i < 300 && !(side = sideFrame(d))?.url().startsWith('http'); i++) await d.sleep(100);
  must(side, 'the app frame loaded');
  // Attached, not visible: the side pane is hidden until the take splits the frame.
  await side.getByText('Nothing here yet.').waitFor({state: 'attached', timeout: 60000});
}

export default async function run(d) {
  const {stage, side, line, cut} = desktopTake(d, import.meta.url);
  const state = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const price = async () => (await stage.act('sql-rows', {sql: "SELECT price FROM products WHERE name = 'Headlamp'"})).rows[0][0];
  const cell = (name) => side.getByRole('cell', {name, exact: true}).or(side.getByRole('gridcell', {name, exact: true})).first();
  // The editor's table list: links in its sidebar, or its menu when the pane is narrow.
  const table = async (name) => {
    const link = side.getByRole('link', {name, exact: true}).first();
    if (!await link.isVisible().catch(() => false)) await d.click(side.getByRole('button', {name: /tables|menu|sidebar/i}).first(), {after: 300});
    await d.click(link, {after: 400});
  };
  const solo = () => d.page.evaluate(() => window.__stage.solo());
  // One real request in the console beside the app, run on camera.
  const ask = async (request) => {
    await d.cf().evaluate((c) => window.consoleSet(c), request);
    await split(d, '', 0.6);
    await d.sleep(500);
    await d.click(d.cf().getByRole('button', {name: /^Run/}), {after: 100});
    await d.cf().waitForFunction(() => window.consoleRuns === 1, null, {timeout: 30000});
    await d.hideCursor();
    return d.cf().evaluate(() => window.consoleLast);
  };

  // --- 1. The code beside the empty page ---------------------------------------------------------
  await split(d, '', 0.6);
  must(await price() === '32.00', 'the Headlamp costs 32.00');
  const n1 = d.say('n1', {wait: false});
  await (await openOn(d, d.cf().getByText('export default').first())).done;
  await n1;

  // --- 2. The install ----------------------------------------------------------------------------
  const n2 = d.say('n2', {wait: false});
  await showMain(d, at('/terminal'), () => typeof window.termSet === 'function');
  await d.cf().evaluate((l) => window.termSet(l), state.install.slice(0, 1));
  await d.sleep(1800);
  await d.cf().evaluate((l) => window.termSet(l), state.install);
  await n2;

  // --- 3. One component --------------------------------------------------------------------------
  const n3 = d.say('n3', {wait: false});
  await stage.act('write');
  await showMain(d, at('/code'), () => document.body.innerText.includes('uri="/graphql"'));
  await d.cf().evaluate(() => window.mark(0));
  for (const name of ['Customers', 'Order Items', 'Orders', 'Products']) await side.getByText(name, {exact: true}).first().waitFor({state: 'attached', timeout: 60000});
  await n3;
  const n3b = d.say('n3b', {wait: false});
  await d.label(side.getByText('Customers, Order Items, Orders, Products'), 'read from the database', {tone: 'good', side: 'bottom'});
  await n3b;
  await d.clearLabels();

  // --- 4. Sam's price ----------------------------------------------------------------------------
  // The app alone: beside it the code would be too narrow to read.
  await solo();
  const n4 = line('n4');
  await table('Products');
  const old = cell('32.00');
  await old.waitFor({timeout: 20000});
  await n4.at('32.00');
  // The page's own mouse: a locator's dblclick misses its cell in the zoomed frame of a take.
  const at32 = await d.box(old);
  await d.moveTo(at32.x + at32.width / 2, at32.y + at32.height / 2, {ms: 350});
  d.sfx('click');
  await d.page.mouse.dblclick(at32.x + at32.width / 2, at32.y + at32.height / 2);
  await side.locator('input:focus').waitFor({timeout: 5000});
  await n4.at('29.50');
  await side.locator('input:focus').fill('');
  await d.type(side.locator('input:focus'), '29.50');
  await d.page.keyboard.press('Enter');
  await side.getByText('1 unsaved row').waitFor({timeout: 10000});
  await n4.at('Save all');
  await d.click(side.getByRole('button', {name: /^Save all/}), {after: 300});
  await side.getByText('1 unsaved row').waitFor({state: 'detached', timeout: 15000});
  await d.hideCursor();
  await n4.done;
  await showMain(d, at('/sql'), () => typeof window.consoleSet === 'function');
  const inDatabase = await ask({title: 'SQL Server', endpoint: 'the shop database', action: 'sql-table',
    request: "SELECT name, price FROM products WHERE name = 'Headlamp'", hero: {column: 'price', label: 'price'}});
  must(JSON.stringify(inDatabase.rows) === '[{"name":"Headlamp","price":"29.50"}]', `SQL Server holds 29.50 (${JSON.stringify(inDatabase)})`);
  const printed = await d.cf().evaluate(() => document.body.innerText);
  must(/Headlamp\s+29\.50/.test(printed) && !printed.includes('NULL'), `the console prints the answer (${printed.slice(0, 300)})`);
  await line('n4b').done;

  // --- 5. A price below zero ---------------------------------------------------------------------
  const n5 = line('n5');
  await showMain(d, at('/rule'), () => !!document.querySelector('[data-testid=rule]'));
  await n5.done;
  await cut(solo);
  const n5b = line('n5b');
  const headlamp = side.locator('tbody tr', {hasText: 'Headlamp'}).first();
  const b = await d.box(headlamp);
  await d.moveTo(b.x + b.width / 2, b.y + b.height / 2, {ms: 300});
  await d.click(headlamp.getByRole('button', {name: /^Edit/}), {after: 400});
  const dialog = side.getByRole('dialog');
  await n5b.at('minus 1');
  const field = dialog.getByLabel(/price/i).first();
  await field.fill('');
  await d.type(field, '-1');
  await d.click(dialog.getByRole('button', {name: 'Save', exact: true}), {after: 200});
  const refusal = dialog.getByText('Price must be at least 0.').first();
  await refusal.waitFor({timeout: 10000});
  await d.hideCursor();
  await n5b.done;
  const n5c = line('n5c');
  await d.frame([dialog], {pad: 60, ms: 700, max: 1.7});
  await n5c.done;
  await cut(async () => {
    await dialog.getByRole('button', {name: 'Cancel', exact: true}).evaluate((b) => b.click());
    await side.getByRole('button', {name: 'Discard', exact: true}).evaluate((b) => b.click());
    await dialog.first().waitFor({state: 'detached', timeout: 10000});
    await showMain(d, at('/graphql-console'), () => typeof window.consoleSet === 'function', {cover: false});
    await split(d, '', 0.6);
  });
  const n5d = line('n5d');
  const answer = await ask({title: 'GraphQL', endpoint: 'POST /graphql, without the form', action: 'graphql',
    request: 'mutation { products(update: {id: 3, price: -1}) }', hero: {path: 'data.products', label: 'the server says'}});
  must(answer.errors?.length && !answer.data?.products, `the server refuses -1 as well (${JSON.stringify(answer).slice(0, 300)})`);
  must(/price/i.test(JSON.stringify(answer.errors)), `the refusal is about the price (${JSON.stringify(answer.errors).slice(0, 300)})`);
  must(await price() === '29.50', 'the price is still 29.50');
  await n5d.done;
  await line('n5e').done;

  // --- 6. The whole page -------------------------------------------------------------------------
  const n6 = line('n6');
  await showMain(d, at('/code'), () => document.body.innerText.includes('uri="/graphql"'));
  await d.cf().evaluate(() => window.mark(0));
  await n6.done;
  await d.hold('the finished Admin page', 600);
  d.mark('tagline');
}
