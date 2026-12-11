// Chapter 1: data that changed when nobody asked it to.
//   H-34  PostgreSQL jsonb 'null' wiped by an edit to another column
//   H-36  an empty binary value edited as text, saved as UTF-16 bytes
//   H-42  SQL Server averages of an integer column truncated
//   H-43  Sum of a text column ended in a raw GraphQL error
import {open, must} from './lib.mjs';

export default async function run(d) {
  const t = await open(d);
  const {S} = t;

  // Off camera: the rows these beats edit hold their seeded values.
  const resetNote = () => t.sql('postgres', "UPDATE note SET meta = 'null'::jsonb, tag = '<b>x</b>' WHERE note_id = 5;");
  const resetBin = () => t.sql('sqlserver', "UPDATE dbo.Attachment SET Content = 0x WHERE FileName = N'empty.bin';");
  await resetNote();
  await resetBin();

  // --- chapter card: the board, this chapter's findings lifted --------------------
  await t.board(['H-34', 'H-36', 'H-42', 'H-43'], {cover: false});
  await d.say('c1');

  // --- H-34 before -------------------------------------------------------------------
  const meta5 = () => S().locator('tbody tr').nth(4).locator('td[data-col-id="meta"]');
  const metaHead = () => S().locator('thead th', {hasText: 'Meta'});
  const h34a = d.say('h34a', {wait: false});
  await t.show(t.url('before', 'postgres', '/note'), 'td[data-col-id="meta"]', {build: 'before'});
  await meta5().scrollIntoViewIfNeeded();
  must((await meta5().innerText()).trim() === 'NULL', `before: note 5's jsonb null shows as NULL (${await meta5().innerText()})`);
  await t.finding('H-34 · P1', 'An edit to one column wipes a JSON null in another');
  await d.frame([meta5(), metaHead()], {pad: 70, ms: 700, max: 1.5});
  await d.label(meta5(), 'a JSON null, shown as NULL', {tone: 'bad'});
  await h34a;
  await d.unfocus({ms: 300});
  await d.clearLabels();
  const h34a2 = d.say('h34a2', {wait: false});
  await editTag(t, 'reviewed');
  await h34a2;
  const p1 = await t.proof('postgres', 'SELECT tag, meta IS NULL AS sql_null\n  FROM note WHERE note_id = 5',
    {column: 'sql_null', label: 'meta IS NULL', bad: true});
  must(p1.rows?.[0]?.sql_null === 't' && p1.rows[0].tag === 'reviewed', `before: psql reads meta as SQL NULL (${JSON.stringify(p1.rows)})`);
  const h34b = d.say('h34b', {wait: false});
  // The cold open is cut from here: the whole console, wide enough that its
  // push never crops the query's left edge.
  await d.frame([d.cf().locator('#req'), d.cf().getByTestId('hero')], {pad: 130, ms: 700, max: 1.3});
  d.mark('h34-proof');
  await h34b;
  await d.unfocus({ms: 300});

  // --- H-34 after --------------------------------------------------------------------
  await resetNote();
  await t.show(t.url('after', 'postgres', '/note'), 'td[data-col-id="meta"]', {build: 'after'});
  await meta5().scrollIntoViewIfNeeded();
  must((await meta5().innerText()).trim() === 'null', `after: note 5's jsonb null reads null (${await meta5().innerText()})`);
  const h34c = d.say('h34c', {wait: false});
  await d.frame([meta5(), metaHead()], {pad: 70, ms: 700, max: 1.5});
  await d.label(meta5(), 'JSON null', {tone: 'good'});
  await h34c;
  await d.unfocus({ms: 300});
  await d.clearLabels();
  const h34c2 = d.say('h34c2', {wait: false});
  await editTag(t, 'reviewed');
  await h34c2;
  const p2 = await t.proof('postgres', 'SELECT tag, meta IS NULL AS sql_null, meta::text AS meta\n  FROM note WHERE note_id = 5', {column: 'meta', label: 'meta'});
  must(p2.rows?.[0]?.sql_null === 'f' && p2.rows[0].meta === 'null' && p2.rows[0].tag === 'reviewed', `after: psql reads the JSON null (${JSON.stringify(p2.rows)})`);
  const h34d = d.say('h34d', {wait: false});
  await d.frame([d.cf().locator('#req'), d.cf().getByTestId('hero')], {pad: 30, ms: 600, max: 1.6});
  await d.sleep(600);
  await t.cause('H-34', 'Cause: the form sent every field', 'and read a JSON null back as SQL NULL');
  await h34d;
  await d.unfocus({ms: 300});
  await resetNote();

  // --- H-36 before -------------------------------------------------------------------
  const binRow = () => S().locator('tbody tr', {has: S().locator('td', {hasText: /^empty\.bin$/})}).first();
  const dlg = () => S().getByRole('dialog');
  const heading = async () => (await dlg().getByRole('heading').innerText()).replace(/\s+/g, ' ');
  await t.show(t.url('before', 'sqlserver', '/attachment'), 'td[data-col-id="content"]', {build: 'before'});
  const h36a = d.say('h36a', {wait: false});
  await t.finding('H-36 · P1', 'Saving an empty binary writes UTF-16 text into varbinary');
  await d.sleep(1800); // the finding reads before the dialog opens under it
  await openContent(t, binRow());
  must(/Text 0 chars/.test(await heading()), 'before: the empty binary opens as text');
  await d.frame([dlg().getByRole('heading'), dlg().getByRole('button', {name: 'Edit'})], {pad: 50, ms: 600, max: 1.5});
  await d.label(dlg().getByRole('button', {name: 'Edit'}), 'binary, edited as text', {tone: 'bad'});
  await d.sleep(900);
  await d.unfocus({ms: 300});
  await d.clearLabels();
  await h36a;
  const h36b = d.say('h36b', {wait: false});
  await d.click(dlg().getByRole('button', {name: 'Edit'}), {after: 200});
  await d.click(dlg().getByRole('textbox', {name: 'Edit content'}), {after: 100});
  await d.page.keyboard.type('hello world', {delay: 45});
  await d.click(dlg().getByRole('button', {name: 'Save'}), {after: 600});
  await h36b;
  const p3 = await t.proof('sqlserver', "SELECT CONVERT(varchar(60), Content, 1) AS Content,\n       DATALENGTH(Content) AS bytes\n  FROM dbo.Attachment WHERE FileName = N'empty.bin'",
    {column: 'bytes', label: 'DATALENGTH(Content)', bad: true}, {frac: 0.5});
  must(p3.rows?.[0]?.bytes === '22' && /^0x680065006C006C006F00/.test(p3.rows[0].Content), `before: 22 bytes of UTF-16 (${JSON.stringify(p3.rows)})`);
  const h36c = d.say('h36c', {wait: false});
  await d.frame([d.cf().locator('#res'), d.cf().getByTestId('hero')], {pad: 30, ms: 600, max: 1.4});
  await h36c;
  await d.unfocus({ms: 300});

  // --- H-36 after --------------------------------------------------------------------
  await resetBin();
  await t.show(t.url('after', 'sqlserver', '/attachment'), 'td[data-col-id="content"]', {build: 'after'});
  const h36d = d.say('h36d', {wait: false});
  await openContent(t, binRow());
  must(/Binary 0 bytes/.test(await heading()), 'after: the empty binary opens as binary');
  must(await dlg().getByRole('button', {name: 'Edit'}).count() === 0, 'after: no Edit on a binary value');
  await d.frame([dlg().getByRole('heading'), dlg().getByText('Empty (0 bytes)')], {pad: 50, ms: 600, max: 1.5});
  await d.label(dlg().getByText('Empty (0 bytes)'), 'binary, no text editor', {tone: 'good'});
  await d.sleep(800);
  await t.cause('H-36', 'Cause: empty was taken for text', 'before the column\'s binary type was checked');
  await h36d;
  await d.unfocus({ms: 300});
  await d.clearLabels();
  await d.page.keyboard.press('Escape');

  // --- H-42: Average of an integer column (wipe, then the row and sqlcmd) -------------
  const chart = async (build) => {
    await d.page.evaluate(() => window.__stage.solo());
    await t.load(t.url(build, 'sqlserver', '/'), 'button');
    await t.press(S().getByRole('button', {name: 'Charts', exact: true}));
    const pane = S().locator('[data-pane="charts"]');
    await pane.getByLabel('Chart table').selectOption({label: 'Order Line'});
    await pane.getByLabel('Chart dimension').selectOption({index: 3});
    await pane.getByLabel('Measure operation').selectOption({label: 'Average'});
    await pane.getByLabel('Measure column').selectOption({label: 'Qty'});
    await t.press(pane.getByRole('button', {name: 'Data table'}));
    await terracotta().waitFor({timeout: 20000});
    await d.sleep(1200);
    await d.stage();
    return pane;
  };
  const terracotta = () => S().getByRole('row', {name: /^Terracotta pot 30 cm/});
  const rowText = async () => (await terracotta().innerText()).replace(/\s+/g, ' ');
  await t.cut(() => chart('before'), {build: 'before'});
  const tBefore = await rowText();
  must(/ 4 /.test(` ${tBefore} `) && !/4\.8/.test(tBefore), `before: Terracotta averages 4 (${tBefore})`);
  const h42a = d.say('h42a', {wait: false});
  await t.finding('H-42 · P1', 'Integer averages truncated on SQL Server');
  await d.sleep(2400);
  await d.unbadge();
  const shotBefore = await d.snapshot();
  await h42a;
  const h42a2 = d.say('h42a2', {wait: false});
  await terracotta().scrollIntoViewIfNeeded();
  await d.sleep(300);
  await d.frame([terracotta()], {pad: 60, ms: 600, max: 1.6});
  await d.label(terracotta(), 'Terracotta pot 30 cm · 4', {tone: 'bad'});
  await h42a2;
  await d.clearLabels();
  await d.unfocus({ms: 0});
  const h42b = d.say('h42b', {wait: false});
  await t.cut(async () => {
    await chart('after');
    await S().locator('[data-pane="charts"]').evaluate((e) => e.scrollTo?.(0, 0));
    await S().getByLabel('Chart table').scrollIntoViewIfNeeded();
  }, {build: 'after'});
  const tAfter = await rowText();
  must(/4\.857/.test(tAfter), `after: Terracotta averages 4.857 (${tAfter})`);
  await d.wipe(shotBefore, {labels: ['BEFORE · whole numbers', 'AFTER · fractions'], ms: 2000});
  await d.uncompare();
  await h42b;
  // The row itself, then sqlcmd's own average.
  await terracotta().scrollIntoViewIfNeeded();
  await d.sleep(300);
  await d.frame([terracotta()], {pad: 60, ms: 600, max: 1.6});
  await d.label(terracotta(), 'Terracotta pot 30 cm · 4.857', {tone: 'good'});
  const h42c = d.say('h42c', {wait: false});
  await d.sleep(1200);
  const p4 = await t.proof('sqlserver', 'SELECT CAST(AVG(Qty * 1.0) AS DECIMAL(10,3)) AS avg_qty\n  FROM dbo.OrderLine WHERE ProductId = 2', {column: 'avg_qty', label: 'AVG(Qty)'});
  must(p4.rows?.[0]?.avg_qty === '4.857', `sqlcmd: Terracotta's true average is 4.857 (${JSON.stringify(p4.rows)})`);
  await d.frame([d.cf().locator('#req'), d.cf().getByTestId('hero')], {pad: 30, ms: 600, max: 1.5});
  await t.cause('H-42', 'Cause: AVG of an int is an int', 'on SQL Server; the dialect now widens it to decimal');
  await h42c;
  await d.unfocus({ms: 300});

  // --- H-43: Sum of a text column --------------------------------------------------------
  const sumOf = async () => {
    const pane = S().locator('[data-pane="charts"]');
    await pane.getByLabel('Chart table').selectOption({label: 'Sales Order'});
    await pane.getByLabel('Chart dimension').selectOption({label: 'Status'});
    await pane.getByLabel('Measure operation').selectOption({label: 'Sum'});
    return pane;
  };
  const err = () => S().getByText(/Cannot query field 'status'/);
  await t.cut(async () => {
    const pane = await chart('before').then(sumOf);
    await pane.getByLabel('Measure column').selectOption({label: 'Status'});
    await err().waitFor({timeout: 15000});
  }, {build: 'before'});
  const h43a = d.say('h43a', {wait: false});
  await t.finding('H-43', 'Sum of a text column ends in a raw GraphQL error');
  await d.frame([err(), S().getByLabel('Measure column')], {pad: 40, ms: 600, max: 1.5});
  await d.label(err(), 'raw GraphQL error', {tone: 'bad'});
  await h43a;
  const h43a2 = d.say('h43a2', {wait: false}); // over the still while the fixed build's chart loads
  await t.cut(() => chart('after').then(sumOf), {build: 'after'});
  await h43a2;
  const col = S().getByLabel('Measure column');
  const opts = (await col.locator('option').allInnerTexts()).filter((o) => !/^Choose/.test(o));
  must(opts.join('|') === 'Order ID|Customer ID|Total', `after: Sum offers numbers only (${opts.join('|')})`);
  const h43b = d.say('h43b', {wait: false});
  await d.frame([col, S().getByLabel('Measure operation')], {pad: 50, ms: 600, max: 1.5});
  await d.label(col, `Sum of: ${opts.join(' · ')}`, {tone: 'good'});
  await d.sleep(600);
  await t.cause('H-43', 'Cause: Sum offered every column', 'the measure picker never checked the column type');
  await h43b;
  await d.unfocus({ms: 300});
  await d.clearLabels();
  await d.unpill();
  d.mark('end');
}

// Edit note 5's tag in the row form and save it.
async function editTag(t, value) {
  const {d, S} = t;
  await t.rowAction(S().locator('tbody tr').nth(4), 'Edit row');
  const tag = S().getByRole('textbox', {name: 'Tag', exact: true});
  await tag.waitFor({timeout: 10000});
  await d.frame([tag, S().getByRole('dialog').getByRole('heading')], {pad: 50, ms: 500, max: 1.5});
  await t.retype(tag, value);
  await d.click(S().getByRole('dialog').getByRole('button', {name: 'Save'}), {after: 300});
  await S().getByRole('dialog').waitFor({state: 'detached', timeout: 15000});
  await d.unfocus({ms: 250});
  await t.park();
}

async function openContent(t, row) {
  const {d, S} = t;
  const cell = row.locator('td[data-col-id="content"]');
  const b = d.onCamera ? await d.onCamera(cell) : await d.box(cell);
  await d.moveTo(b.x + b.width / 2, b.y + b.height / 2, {ms: 400});
  await d.sleep(200);
  await d.click(cell.getByRole('button', {name: 'Expand content'}), {after: 600});
  await S().getByRole('dialog').waitFor({timeout: 10000});
}
