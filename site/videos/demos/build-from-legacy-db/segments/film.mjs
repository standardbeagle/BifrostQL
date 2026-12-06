// build-from-legacy-db: one continuous take on the stage's frame page.
//
// Everything on screen is live: the schema page reads the seeded SQL Server
// database, the desktop UI and the BifrostQL host start on camera (their
// ready times are measured and shown), the React screen is real code that
// Vite hot-loads, and the closing SQL is a real query. The lane is the coding
// assistant's session, scripted: every line in it is a step this take really
// performed, with its real output. The take throws when a claim does not hold.
import {stageClient, showMain, preloadSide, split, unsplit, sideFrame, Lane, secs} from '../../../stage/take.mjs';

const UI = 'http://127.0.0.1:5322';
const APP = 'http://127.0.0.1:5324';
const LANE_W = 760;

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const lane = new Lane(d, {title: 'Claude Code · scripted, real output', maxLines: 18});
  const cf = () => d.cf();
  // The item the whole film follows: the first Cleveland stock row.
  const [{i: item, q: qty0}] = await sqlRows(stage, 'SELECT TOP 1 ItemNo AS i, QtyOnHand AS q FROM dbo.tblStock WHERE DeletedDt IS NULL ORDER BY WhseCode, ItemNo');

  // --- 1. The legacy database --------------------------------------------------
  await d.stage();
  must(st.db.tables === 6 && st.db.rows > 10000, `seeded legacy db (${st.db.tables} tables, ${st.db.rows} rows)`);
  const n1 = d.say('n1', {wait: false});
  const stockCard = cf().locator('[data-table="tblStock"]');
  await d.push(stockCard, {scale: 1.3, ms: 2600});
  await d.sleep(2700);
  const [k1, k2] = [await d.box(stockCard.locator('li.pk').nth(0)), await d.box(stockCard.locator('li.pk').nth(1))];
  const keyRect = {x: Math.min(k1.x, k2.x), y: Math.min(k1.y, k2.y), width: Math.max(k1.x + k1.width, k2.x + k2.width) - Math.min(k1.x, k2.x), height: Math.max(k1.y + k1.height, k2.y + k2.height) - Math.min(k1.y, k2.y)};
  await d.label(keyRect, 'composite key', {tone: 'info'});
  await n1;
  await d.clearLabels();

  // --- 2. Point BifrostQL at it: vault entry + desktop UI, on camera ------------
  await d.unfocus({ms: 500});
  lane.lines.push({t: 'user', s: 'Open HartwellOps in the BifrostQL desktop UI.'});
  await lane.open(LANE_W);
  const n2 = d.say('n2', {wait: false});
  const ui = await stage.act('start-ui');
  // The vault entry as typed, cut after the provider (the rest is host, port,
  // database, user and --password-stdin).
  await lane.call(ui.vaultCommand.replace(/(--provider \S+).*/, '$1 …'));
  await lane.ok(`saved (${secs(ui.vaultMs)}, password from stdin)`);
  await lane.call(ui.command);
  await lane.ok(`ready in ${secs(ui.readyMs)}`);
  must(ui.readyMs < 10000, `desktop UI ready in ${ui.readyMs} ms`);
  await d.sleep(700);
  await lane.close();
  await showMain(d, `${UI}/`, () => !!document.querySelector('[aria-label="Connect to HartwellOps"]'));
  await d.click(cf().getByRole('button', {name: 'Connect to HartwellOps'}), {after: 500});
  const nav = cf().getByRole('navigation', {name: 'Tables'});
  await nav.getByRole('link', {name: /^Tbl Stock/}).waitFor({timeout: 20000});
  await d.click(nav.getByRole('link', {name: /^Tbl Stock/}), {after: 600});
  const cle = () => cf().locator('tbody tr', {hasText: 'Cleveland Main'}).first();
  await cle().waitFor({timeout: 20000});
  await n2;

  // --- 3. The desktop UI: grid and filter, on the film's item -----------------------
  const n3 = d.say('n3', {wait: false});
  await d.click(cf().getByRole('banner').getByRole('combobox'));
  await d.click(cf().getByRole('option', {name: 'Item No', exact: true}));
  await d.type(cf().getByPlaceholder('Search...'), item, {delay: 70});
  await d.page.keyboard.press('Enter');
  const pager = cf().getByText(/^Page 1 of 1$/);
  await pager.waitFor({timeout: 15000});
  const rowsShown = await cf().locator('tbody tr').count();
  const [{c: stocked}] = await sqlRows(stage, `SELECT COUNT(*) AS c FROM dbo.tblStock WHERE ItemNo='${item}'`);
  must(rowsShown === Number(stocked), `filter shows the ${stocked} warehouses that stock ${item} (grid ${rowsShown})`);
  await d.focus(cf().locator('table').first(), {scale: 1.5, ms: 700});
  await d.label(cle().locator('td').nth(2), `${item}: ${stocked} warehouses`, {tone: 'good'});
  d.mark('filtered');
  await n3;
  await d.clearLabels();
  await d.unfocus({ms: 400});

  // --- 4. Schema-validated edit form ---------------------------------------------
  const rb = await d.box(cle());
  await d.moveTo(rb.x + rb.width * 0.6, rb.y + rb.height / 2);
  const n4 = d.say('n4', {wait: false});
  await d.click(cf().getByRole('button', {name: 'Edit row'}).first(), {after: 500});
  const bin = cf().getByLabel(/^Bin Loc/);
  const binWas = await bin.inputValue();
  await d.click(bin);
  await d.page.keyboard.press('End');
  await d.page.keyboard.type('-EAST-MEZZ', {delay: 60});
  const binVal = await bin.inputValue();
  must(binVal.length === 8, `bin input capped at 8 (got ${binVal.length}: ${binVal})`);
  await d.focus(bin, {scale: 1.8, ms: 600});
  await d.label(cf().getByText('8/8'), 'varchar(8)', {tone: 'warn'});
  await n4;
  await d.sleep(400);
  await d.clearLabels();
  // Put the bin back: Cancel then closes a clean form without asking.
  await bin.fill(binWas);
  await d.unfocus({ms: 300});
  await d.click(cf().getByRole('button', {name: 'Cancel'}), {after: 300});
  must(!(await cf().getByText('Discard unsaved changes?').isVisible().catch(() => false)), 'Cancel on a put-back form closes without asking');
  await bin.waitFor({state: 'detached', timeout: 5000});

  // --- 4b. Foreign keys are links -----------------------------------------------------
  const n4b = d.say('n4b', {wait: false});
  const itemLink = cle().locator('a[href^="/tblItem/"]');
  await d.click(itemLink, {after: 1000});
  await cf().getByRole('heading', {name: 'Tbl Item'}).waitFor({timeout: 15000});
  must(d.cf().url().endsWith(`/tblItem/${item}`), `FK link opened tblItem/${item} (${d.cf().url()})`);
  await d.focus(cf().locator('table').first(), {scale: 1.5, ms: 600});
  await d.label(cf().getByRole('cell', {name: item, exact: true}), 'tblItem, via the FK', {tone: 'good'});
  await n4b;
  await d.clearLabels();
  await d.unfocus({ms: 400});

  // --- 5. GraphQL + the React screen ----------------------------------------------
  await lane.clear();
  lane.lines.push({t: 'user', s: 'Start the BifrostQL host on HartwellOps.'});
  await lane.open(LANE_W);
  const n5 = d.say('n5', {wait: false});
  const host = await stage.act('start-host');
  // The stock BifrostQL.Host, built off camera, started here with an
  // appsettings.json that holds only the connection string (no metadata yet).
  await lane.call(host.command.replace(/^dotnet \S*\/(BifrostQL\.Host\.dll)/, 'dotnet $1').replace(/ --contentRoot \S+/, ''));
  await lane.ok(`ready in ${secs(host.readyMs)}`);
  must(host.readyMs < 15000, `host ready in ${host.readyMs} ms`);
  const gq = `{ tblStock(filter: {itemNo: {_eq: "${item}"}, whseCode: {_eq: "CLE"}}) { data { itemNo qtyOnHand } } }`;
  const gr = await gql(gq);
  must(!gr.errors && Number(gr.data?.tblStock?.data?.[0]?.qtyOnHand) === Number(qty0), `GraphQL answers ${item} = ${qty0} (${JSON.stringify(gr).slice(0, 200)})`);
  await lane.call(`POST /graphql  ${gq}`);
  await lane.ok(JSON.stringify(gr.data));
  await lane.user('Build a stock screen for the warehouse team on @bifrostql/react.');
  const w = await stage.act('write-screen');
  const screen = w.files.find((f) => f.file === 'src/InventoryScreen.tsx');
  await lane.call(`Write ${screen.file}  (${screen.lines} lines)`);
  await lane.out('useBifrostTable({ table: "tblStock", columns, filter })');
  await lane.out('useBifrostMutation(buildUpdateMutation("tblStock"))');
  // Meanwhile the desktop UI loads off camera for the split screen: the
  // stock grid filtered to the film's item, sidebar closed, at the quantity.
  await preloadSide(d, `${UI}/`, 0.5);
  let side;
  for (let i = 0; i < 100 && !(side = sideFrame(d)); i++) await d.sleep(100);
  const sideRow = () => side.locator('tbody tr', {hasText: 'Cleveland Main'}).first();
  const sideQty = () => sideRow().locator('td').nth(4);
  const openSideStock = async () => {
    const stockLink = side.getByRole('navigation', {name: 'Tables'}).getByRole('link', {name: /^Tbl Stock/});
    await stockLink.waitFor({state: 'attached', timeout: 20000});
    await stockLink.dispatchEvent('click');
    await sideRow().waitFor({state: 'attached', timeout: 20000});
    const colPick = side.getByRole('banner').getByRole('combobox');
    await colPick.selectOption({label: 'Item No'}).catch(async () => {
      await colPick.dispatchEvent('click');
      await side.getByRole('option', {name: 'Item No', exact: true}).dispatchEvent('click');
    });
    await side.getByPlaceholder('Search...').fill(item);
    await side.getByPlaceholder('Search...').press('Enter');
    await side.getByText(/^Page 1 of 1$/).waitFor({state: 'attached', timeout: 15000});
    if (await side.getByRole('navigation', {name: 'Tables'}).isVisible()) await side.getByRole('button', {name: 'Toggle sidebar'}).dispatchEvent('click');
    await side.waitForTimeout(400);
    await sideQty().evaluate((td) => td.scrollIntoView({block: 'nearest', inline: 'nearest'}));
  };
  await openSideStock();
  await showMain(d, `${APP}/`, () => !!document.querySelector('td[data-field="qtyOnHand"]'));
  const chip = cf().getByTestId('row-key');
  must((await chip.innerText()).includes('whseCode + itemNo'), 'row key comes from the composite PK');
  await d.label(chip, 'from the schema', {tone: 'good'});
  await n5;
  await d.clearLabels();

  // --- 6. Same row, two apps, one database ---------------------------------------
  await lane.close();
  const first = cf().locator('tbody tr').first();
  must(await first.locator('td[data-field="itemNo"]').innerText() === item, `web screen's first row is CLE/${item}`);
  await split(d, `${UI}/`, 0.5);
  await d.sleep(300);
  const qtyCell = first.locator('td[data-field="qtyOnHand"]');
  const before = Number(await qtyCell.innerText());
  must(before === Number(qty0), `web screen shows ${qty0}`);
  must(Number((await sideQty().innerText()).trim()) === before, `desktop grid shows ${before} before the edit`);
  const after = before + 25;
  const n8 = d.say('n8', {wait: false});
  await d.frame([first, sideRow()], {pad: 60, ms: 800});
  await d.sleep(900); // the edit lands on "change the count here"
  await d.click(qtyCell);
  await d.page.keyboard.press('ControlOrMeta+A');
  await d.page.keyboard.type(String(after), {delay: 80});
  await d.page.keyboard.press('Enter');
  await d.sleep(600);
  must(Number(await qtyCell.innerText()) === after, `web screen shows ${after}`);
  const [{q}] = await sqlRows(stage, `SELECT QtyOnHand AS q FROM dbo.tblStock WHERE WhseCode='CLE' AND ItemNo='${item}'`);
  must(Number(q) === after, `SQL has ${after} for CLE/${item} (got ${q})`);
  // Reload the desktop app (its grid caches rows; only a reload re-reads).
  // The reload's blank frames sit under a still; it reopens the same grid.
  await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
  await side.goto(`${UI}/`);
  await openSideStock();
  await d.page.evaluate(() => window.__stage.uncover());
  await d.sleep(200);
  const sideVal = Number((await sideQty().innerText()).trim());
  must(sideVal === after, `desktop grid shows ${after} after the reload (got ${sideVal})`);
  await d.badge(`${before} → ${after}`, `CLE / ${item}: web screen, desktop editor and SQL Server agree`, {tone: 'good', mode: 'stamp', at: 'bottom', holdMs: 2600});
  await n8;
  await d.sleep(500);
  await d.unfocus({ms: 400});

  // --- 7. Metadata: the rules, enforced by the server (the climax) -----------------
  await unsplit(d);
  const beforeMeta = await d.snapshot();
  await lane.clear();
  lane.lines.push({t: 'call', s: 'Edit appsettings.json  BifrostQL:Metadata'});
  await lane.open(LANE_W);
  const n6 = d.say('n6', {wait: false});
  const meta = await stage.act('metadata');
  for (const m of metaLines(meta.appsettings)) await lane.out(m);
  await n6;
  const n7 = d.say('n7', {wait: false});
  await lane.call('restart BifrostQL.Host');
  await lane.ok(`ready in ${secs(meta.readyMs)}`);
  await showMain(d, `${APP}/?r=1`, () => [...document.querySelectorAll('th')].some((t) => t.textContent.includes('On hand')));
  const heads = await cf().locator('th').allInnerTexts();
  must(heads.some((h) => h.includes('Reorder at') && h.includes('🔒')), `Reorder at is locked (${heads.join('|')})`);
  await d.wipe(beforeMeta, {labels: ['BEFORE', 'AFTER'], ms: 1300});
  await d.focus(cf().locator('thead'), {scale: 1.4, ms: 700});
  // ... and the lock is the server's: the host refuses a write to it.
  const probeQuery = `mutation { tblStock(update: {whseCode: "CLE", itemNo: "${item}", reorderPt: 5}) }`;
  const probe = await gql(probeQuery);
  must(probe.errors?.length && /reorderPt/.test(probe.errors[0].message), `host refuses reorderPt writes (${JSON.stringify(probe).slice(0, 200)})`);
  await lane.call(`POST /graphql  ${probeQuery}`);
  await lane.show({t: 'err', s: probe.errors[0].message.slice(0, 90)});
  await d.badge('Refused by the server', 'reorderPt is no longer in the GraphQL update input', {tone: 'warn', mode: 'stamp', at: 'bottom', holdMs: 3000});
  d.mark('rules');
  await n7;
  await d.sleep(600);
  await d.unfocus({ms: 400});

  // --- 8. Soft delete ---------------------------------------------------------------
  await lane.clear();
  const n9 = d.say('n9', {wait: false});
  const count = cf().getByTestId('row-count');
  const countBefore = (await count.innerText()).trim();
  await d.click(cf().getByRole('button', {name: `Remove ${item}`}), {after: 900});
  must(await cf().locator(`tr[data-row="${item}"]`).count() === 0, `${item} left the screen`);
  const countAfter = (await count.innerText()).trim();
  must(countAfter !== countBefore, `row count changed (${countBefore} → ${countAfter})`);
  const sql = `SELECT ItemNo, QtyOnHand, DeletedDt FROM dbo.tblStock WHERE WhseCode='CLE' AND ItemNo='${item}'`;
  const rows = await sqlRows(stage, sql);
  must(rows.length === 1 && rows[0].DeletedDt && rows[0].DeletedDt !== 'NULL', `row still in SQL with DeletedDt (${JSON.stringify(rows)})`);
  await lane.call(`sqlcmd -Q "${sql}"`);
  await lane.out(`${rows[0].ItemNo}  ${rows[0].QtyOnHand}  ${rows[0].DeletedDt}`);
  await d.badge('Still in SQL Server', `${rows[0].ItemNo} · ${rows[0].QtyOnHand} on hand · DeletedDt ${rows[0].DeletedDt.slice(0, 16)} · screen ${countBefore} → ${countAfter}`, {tone: 'good', mode: 'stamp', at: 'bottom', holdMs: 3400});
  await n9;
  await d.sleep(1300);
  d.mark('tagline');
}

// POST a GraphQL document to the take's BifrostQL host.
async function gql(query) {
  return (await fetch('http://127.0.0.1:5323/graphql', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query})})).json();
}

// Run SQL through the stage and parse sqlcmd's tab-separated output (no
// headers): the column names come from the SELECT list's aliases.
async function sqlRows(stage, sql) {
  const cols = sql.replace(/^SELECT\s+/i, '').split(/\s+FROM\s+/i)[0].split(',').map((c) => c.trim().split(/\s+AS\s+/i).pop());
  const {out} = await stage.act('sql', {sql});
  return out.split('\n').map((l) => l.trimEnd()).filter((l) => l.trim()).map((l) => {
    const v = l.split('\t');
    return Object.fromEntries(cols.map((c, i) => [c, (v[i] ?? '').trim()]));
  });
}

// The six label rules collapse to one line that names three of them; the
// table rule is shown key by key, verbatim.
function metaLines(appsettings) {
  const m = JSON.parse(appsettings).BifrostQL.Metadata;
  const labels = m.map((r) => r.match(/^dbo\.tblStock\.(\w+) \{ label: ([^}]+?) \}$/)).filter(Boolean);
  const table = m.find((r) => /^dbo\.tblStock \{/.test(r));
  const keys = table.replace(/^dbo\.tblStock \{\s*|\s*\}$/g, '').split(/;\s*/);
  return [
    `${labels.length} labels: ${labels.slice(3, 5).map(([, c, l]) => `${c} → ${l}`).join(', ')}, …`,
    'dbo.tblStock {',
    ...keys.map((k) => `  ${k};`),
    '}',
  ];
}
