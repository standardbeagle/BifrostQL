// json-attachments: a caller asks about a tent and a stove.
//
// First the raw values, as a query returns them; then the same cells opened in
// the grid's side panel. The saved edit is read back from SQL Server and the
// picture is fetched from its own address.
import {desktopSetup, desktopTake, openOn} from '../../../stage/desktop-take.mjs';

export const setup = desktopSetup;

export default async function run(d) {
  const {side, line, cut, sql, must, paneButton} = desktopTake(d, import.meta.url);
  const grid = side.getByRole('grid').first();
  const row = grid.locator('tbody tr').first();
  const panel = side.getByRole('dialog').first();
  const reads = async (loc, pattern, what) => {
    for (let i = 0; i < 80; i++) { if (pattern.test(await loc.innerText().catch(() => ''))) return; await d.sleep(150); }
    must(false, `${what} (reads: ${(await loc.innerText()).slice(0, 300)})`);
  };
  // A picture or a page of a manual, whole, with the panel's header above it.
  const whole = async (what) => {
    const b = await d.box(panel), w = await d.box(what);
    await d.frame([{x: b.x, y: b.y, width: b.width, height: w.y + w.height - b.y + 30}], {pad: 0, ms: 700, max: 1.9});
  };
  // The panel is as tall as the window: the camera goes to its upper part.
  const closeUp = async (height = 560) => {
    const b = await d.box(panel);
    await d.frame([{x: b.x, y: b.y, width: b.width, height}], {pad: 0, ms: 700, max: 1.9});
  };
  const button = (name) => side.locator('.sql-console').getByRole('button', {name: new RegExp(`^${name} \\(`)});
  const expand = async (which) => {
    await d.click(which(row.getByRole('button', {name: 'Expand content'})), {after: 300});
    await panel.waitFor({timeout: 15000});
  };

  // --- 1. What the query returns ----------------------------------------------------------------
  await paneButton('SQL').evaluate((b) => b.click());
  await side.locator('.sql-console .cm-content').evaluate((e) => e.focus());
  await d.page.keyboard.insertText('SELECT file_name, specs, content FROM product_docs WHERE file_name IS NOT NULL;');
  await d.page.keyboard.press('Control+Enter');
  const results = side.locator('.sql-console__results');
  await reads(results, /tent\.png[\s\S]*"sleeps":2[\s\S]*395 bytes/, 'the query result shows the raw JSON and a byte count');
  const n1 = line('n1');
  await (await openOn(d, results.getByText('tent.png').first())).done;
  await n1.at('395');
  await d.frame([results.getByText(/395 bytes/).first()], {pad: 260, ms: 800, max: 1.5});
  await n1.done;

  // --- 2. The same table, in the grid -----------------------------------------------------------
  const n2 = line('n2');
  await d.unfocus({ms: 300});
  await n2.at('table');
  await d.click(paneButton('Data'), {after: 400});
  await reads(row, /tent\.png/, "the tent's row is first");
  await d.hideCursor();
  await n2.done;

  // --- 3. The spec sheet ------------------------------------------------------------------------
  const n3 = line('n3');
  await expand((b) => b.first());
  await reads(panel, /"sleeps": 2,[\s\S]*"weight_kg": 2\.40[\s\S]*"green"[\s\S]*"orange"/, 'the panel lays the JSON out');
  await d.hideCursor();
  await n3.done;
  const n3b = line('n3b');
  await closeUp();
  await n3b.done;

  // --- 4. It sleeps three -----------------------------------------------------------------------
  const n4 = line('n4');
  await n4.at('Edit');
  await d.click(panel.getByRole('button', {name: /^Edit/}), {after: 300});
  const box = panel.getByRole('textbox');
  const caret = (await box.inputValue()).indexOf('"sleeps": 2') + '"sleeps": 2'.length;
  must(caret > 10, 'the editor holds the sleeps value');
  await box.evaluate((e, to) => { e.focus(); e.setSelectionRange(to - 1, to); }, caret);
  await d.sleep(500);
  await d.page.keyboard.type('3');
  await n4.done;
  await d.unfocus({ms: 300});
  await d.click(panel.getByRole('button', {name: 'Save', exact: true}), {after: 300});
  await reads(panel, /"sleeps": 3/, 'the panel shows the new value');
  await panel.getByRole('button', {name: /^Edit/}).waitFor({timeout: 15000});
  must((await sql("SELECT JSON_VALUE(specs, '$.sleeps') FROM product_docs WHERE id = 1"))[0][0] === '3', 'the database says the tent sleeps three');
  await d.hideCursor();
  const n4b = line('n4b');
  await closeUp();
  await n4b.done;

  // --- 5. The picture ---------------------------------------------------------------------------
  await cut(async () => {
    if (await panel.isVisible()) { await d.page.keyboard.press('Escape'); await panel.waitFor({state: 'hidden', timeout: 10000}); }
    await row.getByRole('button', {name: 'Expand content'}).last().evaluate((b) => b.scrollIntoView({inline: 'center', block: 'nearest'})); // Content lies past the window's right edge
  });
  const n5 = line('n5');
  await expand((b) => b.last());
  await reads(panel, /PNG image[\s\S]*395 bytes[\s\S]*tent\.png/, 'the panel names a PNG of 395 bytes, tent.png');
  const image = panel.locator('img').first();
  await image.waitFor({timeout: 10000});
  must(await image.evaluate((i) => i.complete && i.naturalWidth > 0), 'the picture is drawn');
  await d.hideCursor();
  await n5.done;
  const n5b = line('n5b');
  await whole(image);
  await n5b.done;

  // --- 6. How it knows --------------------------------------------------------------------------
  const n6 = line('n6');
  await n6.at('Hex view');
  await d.click(panel.getByRole('button', {name: 'Hex view'}), {after: 300});
  await reads(panel, /89\s*50\s*4e\s*47/i, 'the first bytes are those of a PNG');
  await d.hideCursor();
  await n6.done;

  // --- 7. The stove's manual --------------------------------------------------------------------
  const preview = panel.getByRole('button', {name: 'Preview'});
  const n7 = line('n7');
  await d.unfocus({ms: 300});
  await d.click(preview, {after: 200});
  await n7.at('row');
  await d.click(panel.getByRole('button', {name: 'Next row'}), {after: 300});
  await reads(panel, /PDF document[\s\S]*Page 1 of 2/, "the stove's manual opens on page 1 of 2");
  await n7.done;
  const n7b = line('n7b');
  await n7b.at('Next page');
  await d.click(panel.getByRole('button', {name: 'Next page'}), {after: 200});
  await reads(panel, /Page 2 of 2/, 'the manual shows its page two');
  await d.hideCursor();
  await closeUp();
  await n7b.done;

  // --- 8. The first query again ------------------------------------------------------------------
  await cut(async () => {
    await d.page.keyboard.press('Escape');
    await panel.waitFor({state: 'hidden', timeout: 10000});
    await paneButton('SQL').evaluate((b) => b.click());
    await button('Run').waitFor({timeout: 10000});
  });
  const n8 = line('n8');
  await d.click(button('Run'), {after: 200});
  await reads(results, /tent\.png[\s\S]*"sleeps": 3/, 'the first query shows the new value');
  await d.frame([results.getByText('tent.png').first(), results.getByText(/"sleeps": 3/).first()], {pad: 60, ms: 700, max: 1.5});
  await n8.done;

  // --- 9. The same picture for your own app -----------------------------------------------------
  const address = '/_blob/product_docs/content?k.id=1';
  const url = new URL(address, side.url()).href;
  const fetched = await side.evaluate(async (to) => {
    const r = await fetch(to);
    return {status: r.status, type: r.headers.get('content-type'), bytes: (await r.arrayBuffer()).byteLength};
  }, address);
  must(fetched.status === 200 && fetched.type === 'image/png' && fetched.bytes === 395, `the address answers with the picture (${JSON.stringify(fetched)})`);
  await cut(async () => {
    await d.page.evaluate((to) => { window.__stage.show(to); window.__stage.unsplit(); }, url);
    const shown = () => d.page.frames().find((f) => f.name() === 'app');
    for (let i = 0; i < 60 && !(shown()?.url() === url && await shown().locator('img').count().catch(() => 0)); i++) await d.sleep(100);
    must(shown()?.url() === url && await shown().locator('img').evaluate((i) => i.naturalWidth > 0), 'the browser shows the picture from its address');
  });
  const n9 = line('n9');
  const pic = d.page.frames().find((f) => f.name() === 'app').locator('img');
  await d.frame([pic], {pad: 60, ms: 900, max: 4});
  await n9.at('/_blob');
  await d.label(pic, address, {tone: 'info'});
  await n9.done;
  await d.hold('the picture from its own address', 700);
  d.mark('tagline');
}
