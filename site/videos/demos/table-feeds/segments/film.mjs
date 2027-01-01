// table-feeds: one continuous take on the stage's frame page.
//
//   1. The email nobody sent, and what BifrostQL does about it.
//   2. SQL Server's products table.
//   3. BifrostQL's settings: one metadata rule on dbo.products.
//   4. curl on the feed: 401, then the Atom feed.
//   5. The real Miniflux: Leo subscribes, three entries, a masked address.
//   6. A refresh with nothing new: the host's own log says 304.
//   7. A new product in SQL Server.
//   8. The next refresh, and it is on top.
//
// Miniflux, curl and every row are live; the take stops when an answer is
// not the one the narration claims, or a page holds the feed's token.
import {startOf, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  trouble: [4700, 7100], columns: [[2700, 'name'], [3600, 'name', 'description'], [4700, 'name', 'description', 'published_at']], work: 7700,
  config: [[500, 'table'], [2900, 'feed-timestamp'], [4600, 'feed-title'], [5800, 'feed-body'], [7400, 'feed-link']],
  curl: [1500, 4300, 6300], subscribe: [200, 4300], quiet: [200, 2300, 5000], product: [0, 3200], refresh: [300, 1900],
};
const PRODUCTS = ['Headlamp', 'Camp stove', 'Trail tent'];

export default async function run(d) {
  const stage = stageClient(d);
  const {miniflux, address} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (url, ready) => showMain(d, url, ready, {cover: false});
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const reveal = (...ids) => cf().evaluate((xs) => window.reveal(...xs), ids);
  const terminal = (p = '/terminal') => show(at(p), () => typeof window.term === 'function');
  // Resolves as the lines are up; a typed command goes on typing.
  const term = (lines, marks = [], bad = false) => cf().evaluate(([l, m, b]) => { window.term(l, m, b); }, [lines, marks, bad]);
  const masked = async () => must(!(await stage.act('leaks', {text: await cf().content()})).leaks, 'the feed token is masked on this page');
  const reader = async (path, ready) => { await show(`${miniflux}${path}`, ready); await masked(); };
  // Miniflux lists exactly these entries, in this order.
  const lists = async (want) => {
    for (let i = 0; ; i++) {
      const seen = (await cf().locator('.entry-item .item-title').allInnerTexts().catch(() => [])).map((t) => t.trim());
      if (String(seen) === String(want)) break;
      must(i < 80, `Miniflux lists ${want} (it has ${seen})`);
      await d.sleep(100);
    }
    await masked();
  };

  // --- 1. The trouble -----------------------------------------------------------------------------
  await cf().waitForFunction(() => !!document.getElementById('chain'), null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 40, y: 40, width: 760, height: 380}, ms: 3800, scale: 1}); // open on motion, out to the whole page
  await reveal('mail');
  await d.sleep(450);
  d.mark('open');
  const n1 = beat('n1');
  for (const [i, id] of ['reader', 'chain'].entries()) { await n1.at(CUES.trouble[i]); await reveal(id); }
  await d.sleep(450);
  d.mark('n1-chain');
  await n1.said;

  // --- 2. The table ---------------------------------------------------------------------------------
  await cut(() => show(at('/products'), () => typeof window.col === 'function'));
  const n2 = beat('n2');
  for (const [ms, ...cols] of CUES.columns) { await n2.at(ms); await cf().evaluate((c) => window.col(...c), cols); }
  await n2.at(CUES.work);
  await reveal('work');
  await d.sleep(450);
  d.mark('n2-work');
  await n2.said;

  // --- 3. The settings ------------------------------------------------------------------------------
  await cut(() => show(at('/config'), () => typeof window.part === 'function'));
  const n3 = beat('n3');
  for (const [ms, ...parts] of CUES.config) { await n3.at(ms); await cf().evaluate((p) => window.part(...p), parts); }
  await d.sleep(400);
  d.mark('n3-link');
  await n3.said;

  // --- 4. curl --------------------------------------------------------------------------------------
  await cut(() => terminal());
  const n4 = beat('n4');
  const bare = await stage.act('curl-bare');
  must(/^HTTP\/1\.1 401 /.test(bare.out) && !/<feed/.test(bare.out), `no token is 401 (${bare.out})`);
  const feed = await stage.act('curl-feed');
  const titles = [...feed.out.matchAll(/<title>([^<]*)<\/title>/g)].map((m) => m[1]);
  must(/<feed xmlns="http:\/\/www\.w3\.org\/2005\/Atom">/.test(feed.out) && String(titles.slice(1)) === String(PRODUCTS), `the Atom feed holds three products, newest first (${feed.out})`);
  await n4.at(CUES.curl[0]);
  await term([{cmd: bare.cmd, typed: true}]);
  await n4.at(CUES.curl[1]);
  await term([{cmd: bare.cmd}, {out: bare.out}], ['401 Unauthorized'], true);
  d.mark('n4-401');
  await n4.at(CUES.curl[2]);
  await term([{cmd: feed.cmd}, {out: feed.out}], [...PRODUCTS, ...[1, 2, 3].map((id) => `https://shop.example/products/${id}`)]);
  d.mark('n4-feed');
  await n4.said;
  await d.hold('payoff: the feed', 500);

  // --- 5. Miniflux ------------------------------------------------------------------------------------
  await cut(() => reader('/subscribe', () => !!document.getElementById('form-url')));
  const n5 = beat('n5');
  await n5.at(CUES.subscribe[0]);
  await d.type(cf().locator('#form-url'), address, {delay: 24, ms: 350, after: 60});
  d.mark('n5-address');
  await d.click(cf().getByRole('button', {name: /find a feed/i}), {ms: 400});
  await lists(PRODUCTS);
  d.mark('n5-entries');
  await n5.at(CUES.subscribe[1]);
  await cut(async () => { await d.hideCursor(); await reader('/feed/1/edit', () => !!document.getElementById('form-feed-url')); });
  must((await cf().locator('#form-feed-url').inputValue()) === address, 'the address shows with its token masked');
  await d.focus(await startOf(d, cf().locator('#form-feed-url')), {scale: 1.2, ms: 800});
  d.mark('n5-key');
  await n5.said;
  await d.sleep(300);

  // --- 6. Nothing new -------------------------------------------------------------------------------------
  const refresh = async () => {
    await d.click(cf().locator('.item-meta-icons-refresh a').first(), {ms: 450});
    await cf().waitForFunction(() => !!document.querySelector('.entry-item'), null, {timeout: 15000});
  };
  const feeds = () => cut(() => reader('/feeds', () => /Last check/i.test(document.body.innerText)));
  await feeds();
  const n6 = beat('n6');
  await n6.at(CUES.quiet[0]);
  await d.focus(await startOf(d, cf().locator('.feed-item').first()), {scale: 1.25, ms: 900}); // Last check, Next check
  await n6.at(CUES.quiet[1]);
  await refresh();
  await d.unfocus({ms: 300});
  await lists(PRODUCTS);
  const {entry, grep} = await stage.act('last-request');
  must(/Path: \/feeds\/products\.atom/.test(entry) && /StatusCode: 304/.test(entry), `Miniflux' refresh is answered 304 (${entry})`);
  const version = /^\s*If-None-Match: (?!\[Redacted).+/m.exec(entry)?.[0].trim();
  must(version, `Miniflux says which version it has (${entry})`);
  d.mark('n6-refreshed');
  await n6.at(CUES.quiet[2]);
  await cut(async () => { await d.hideCursor(); await terminal('/log'); await term([{cmd: grep.cmd}, {out: grep.out}], ['If-None-Match', 'StatusCode: 304']); });
  d.mark('n6-304');
  await n6.said;
  await d.sleep(300);

  // --- 7. A new product ---------------------------------------------------------------------------------
  await cut(() => terminal('/sql'));
  const n7 = beat('n7');
  const insert = "INSERT INTO products (name, price, description, published_at)\n   VALUES ('Trekking poles', 45.00, 'Carbon, pair', SYSUTCDATETIME());";
  await n7.at(CUES.product[0]);
  await term([{cmd: insert, prompt: '1>', typed: true}]);
  await n7.at(CUES.product[1]);
  const done = await stage.act('new-product');
  must(done.insert === insert && /1 rows? affected/.test(done.inserted), `SQL Server took the product (${JSON.stringify(done)})`);
  await term([{cmd: done.insert, prompt: '1>'}, {out: done.inserted}], ['1 rows affected']);
  d.mark('n7-insert');
  await n7.said;
  await d.sleep(400);

  // --- 8. The next refresh ------------------------------------------------------------------------------
  await feeds();
  const n8 = beat('n8');
  await n8.at(CUES.refresh[0]);
  await d.focus(await startOf(d, cf().locator('.feed-item').first()), {scale: 1.25, ms: 700}); // Last check, Next check
  d.mark('n8-before');
  await n8.at(CUES.refresh[1]);
  await refresh();
  await d.unfocus({ms: 300});
  await lists(['Trekking poles', ...PRODUCTS]);
  must((await stage.act('feed')).errors === 0, 'Miniflux has read the feed without errors');
  await d.focus(await startOf(d, cf().locator('.entry-item').first()), {scale: 1.35, ms: 700});
  await d.label(cf().locator('.entry-item .item-title').first(), 'new', {tone: 'good', only: true}); // Miniflux prints it in grey
  d.mark('n8-top');
  await n8.said;
  await d.hold('payoff: the new product', 1200);

  d.mark('tagline');
}
