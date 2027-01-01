// odata-live: one continuous take on the stage's frame page.
//
//   1. Mia's exported copy, and the order that is not in it.
//   2. SQL Server's orders, two regions in it; where BifrostQL stands; its settings.
//   3. The real Excel: From OData Feed, the west login, three orders.
//   4. A new order in SQL Server, and Excel's Refresh.
//   5. The same feed with the east login.
//
// The Excel parts are clips of the real program (excel/take.ps1); the take
// asks the live feed for the orders each one shows, and stops if they differ.
import {onPage, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {copy: [3300, 5900], regions: 3000, chain: [[2300, 'reads', 'db'], [4300, 'feed', 'excel']], config: [[300, 0], [4700, 1, 2]], navigator: 7800, ran: 5750, inserted: 1900};
// Places in the worksheet clips, in the page's pixels.
const TABLE = {x: 0, y: 220, width: 640, height: 327}, WARNING = {x: 400, y: 150, width: 760, height: 388}, REFRESH = {x: 400, y: 0, width: 420, height: 214};

export default async function run(d) {
  const stage = stageClient(d);
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(200); }
  };
  const show = (url, ready) => showMain(d, url, ready, {cover: false});
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const reveal = (...ids) => cf().evaluate((xs) => window.reveal(...xs), ids);
  const light = (...marks) => cf().evaluate((ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(Number(l.dataset.mark ?? -1)))), marks);
  const clip = (name) => cut(() => show(at(`/excel/${name}`), () => window.clipReady === true));
  const play = () => cf().evaluate(() => window.clipPlay());
  const clipAt = (t) => cf().waitForFunction((s) => window.clipEnded() || window.clipTime() >= s, t, {timeout: 30000});
  const feeds = async (login, ids) => { const got = (await stage.act('feed', {login})).ids; must(String(got) === String(ids), `the feed answers ${login} with orders ${ids} (got ${got})`); };

  // --- 1. The copy -----------------------------------------------------------------------------------
  await cf().waitForFunction(() => !!document.getElementById('way'), null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 20, y: 20, width: 1180, height: 602}, ms: 3800, scale: 1}); // open on motion, out to the whole page
  await d.sleep(450);
  d.mark('open');
  const n1 = beat('n1');
  await n1.at(CUES.copy[0]);
  await reveal('late');
  await n1.at(CUES.copy[1]);
  await reveal('way');
  await d.sleep(450);
  d.mark('n1-way');
  await n1.said;

  // --- 2. The table, the library, the settings -----------------------------------------------------------
  await cut(() => show(at('/orders'), () => typeof window.lit === 'function'));
  const n2 = beat('n2');
  await n2.at(CUES.regions);
  await cf().evaluate(() => window.lit('west'));
  await d.sleep(450);
  d.mark('n2-west');
  await n2.said;
  await cut(() => show(at('/chain'), () => { if (!document.getElementById('excel')) return false; window.reveal('lib'); return true; }));
  const n3 = beat('n3');
  for (const [ms, ...ids] of CUES.chain) { await n3.at(ms); await reveal(...ids); }
  await d.sleep(450);
  d.mark('n3-chain');
  await n3.said;
  await cut(() => show(at('/config'), () => !!document.querySelector('[data-mark="2"]')));
  const n4 = beat('n4');
  for (const [ms, ...marks] of CUES.config) {
    await n4.at(ms);
    await light(...marks);
    await cf().evaluate((k) => [...document.querySelectorAll(`[data-mark="${k}"]`)].pop().scrollIntoView({behavior: 'smooth', block: 'nearest'}), marks.at(-1));
  }
  await d.sleep(700);
  must(await cf().evaluate(() => [...document.querySelectorAll('[data-mark="2"]')].every((l) => l.getBoundingClientRect().bottom <= innerHeight)), 'the east login is on screen');
  d.mark('n4-logins');
  await n4.said;

  // --- 3. Excel, as west -----------------------------------------------------------------------------------
  await feeds('west', [1, 3, 4]);
  await clip('connect');
  const n5 = beat('n5');
  await play();
  await clipAt(1.9);
  d.mark('n5-menu');
  await n5.said;
  await clipAt(99); // to the end: the whole address
  d.mark('n5-address');
  await clip('signin');
  const n6 = beat('n6');
  await play();
  await clipAt(2.8);
  await cf().evaluate(async () => { document.getElementById('v').pause(); await window.clipSeek(2.9); }); // west, its password and Excel's warning
  await d.push(onPage(d, WARNING), {scale: 1.5, ms: 1000});
  d.mark('n6-login');
  await n6.at(CUES.navigator);
  await d.unfocus({ms: 400});
  await play();
  await clipAt(4.4);
  d.mark('n6-tables');
  await n6.said;
  await clip('orders');
  const n7 = beat('n7');
  await play();
  await clipAt(1.3);
  d.mark('n7-preview');
  await clipAt(3.2);
  await d.push(onPage(d, TABLE), {scale: 1.7, ms: 1100});
  d.mark('n7-rows');
  await n7.at(CUES.ran);
  await cut(() => show(at('/ran'), () => !!document.querySelector('[data-mark="0"]')));
  await light(0, 1);
  await d.sleep(450);
  d.mark('n7-ran');
  await n7.said;
  await d.sleep(300);

  // --- 4. A new order -----------------------------------------------------------------------------------------
  const order = await stage.act('new-order');
  must(/^6\s[^]*1 rows? affected/.test(order.inserted), `SQL Server took the order (${JSON.stringify(order)})`);
  await feeds('west', [1, 3, 4, 6]);
  const term = (...lines) => cf().evaluate((ls) => window.termSet(ls), lines);
  await cut(async () => { await show(at('/sql'), () => typeof window.termSet === 'function'); await term({t: 'cmd', s: order.insert}); });
  const n8 = beat('n8');
  await n8.at(CUES.inserted);
  await term({t: 'cmd', s: order.insert}, {t: 'out', s: order.inserted});
  await d.sleep(300);
  d.mark('n8-inserted');
  await n8.said;
  await clip('refresh');
  const n9 = beat('n9');
  await play();
  await clipAt(1.9);
  d.mark('n9-refresh');
  await d.push(onPage(d, TABLE), {scale: 1.7, ms: 900});
  await clipAt(4.5); // order 6 is there from 3 s
  await n9.said;
  d.mark('n9-order-6');
  await d.hold('payoff: order 6 is in Excel', 700);

  // --- 5. Excel, as east --------------------------------------------------------------------------------------
  await feeds('east', [2, 5]);
  await clip('east');
  const n10 = beat('n10');
  await play();
  await clipAt(2.2);
  d.mark('n10-login');
  await clipAt(4.4); // the cut to the loaded rows is at 3.9 s
  await d.push(onPage(d, TABLE), {scale: 1.7, ms: 900});
  d.mark('n10-rows');
  await n10.said;
  await d.sleep(300);

  // --- 6. What it is not ------------------------------------------------------------------------------------------
  await cut(async () => { await show(at('/excel/refresh'), () => window.clipReady === true); await cf().evaluate(() => window.clipSeek(7.2)); });
  const n11 = beat('n11');
  await d.push(onPage(d, REFRESH), {scale: 1.7, ms: 1100});
  d.mark('n11-refresh');
  await n11.at(2350);
  const write = await stage.act('delete');
  must(/ 405 /.test(write.out), `the feed refuses a write (${write.out})`);
  await cut(async () => { await show(at('/term'), () => typeof window.termSet === 'function'); await term({t: 'cmd', s: write.cmd}); });
  await d.sleep(500);
  await term({t: 'cmd', s: write.cmd}, {t: 'out', s: write.out});
  d.mark('n11-refused');
  await n11.said;
  await d.sleep(600);

  d.mark('tagline');
}
