// chat-in-your-app: one continuous take on the stage's frame page.
//
//   1. The shop's own orders page, as Wes sees it: no totals.
//   2. Wes asks in the app: the lookups, then the answer.
//   3. Eve, who looks after the east, asks the same question and gets another order.
//   4. Wes's follow-up, with the first answer still there.
//   5. What sits behind the panel, drawn; the settings; the one call.
//   6. Wes's conversation read back in SQL Server.
//
// The conversations are real (see upstream.mjs); the take shows their events at
// the voice's pace and stops when they did not go the way the voice says.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// ms into a line at which each thing it names appears.
const CUES = {open: 200, ask: 700, eve: 700, next: 400, parts: [2200, 3500, 4400, 6500], ours: 7900, settings: [1300, 4050, 9650], call: 1600};

export default async function run(d) {
  const stage = stageClient(d);
  const {first, next, eve, orders, eveOrders} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const page = (path, ready) => showMain(d, at(path), ready, {cover: false});
  const light = (...marks) => cf().evaluate((ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(Number(l.dataset.mark ?? -1)))), marks);
  const app = () => typeof window.play === 'function';
  const marked = () => !!document.querySelector('[data-mark="0"]');

  // What the voice claims about the conversations and the page.
  must(JSON.stringify(orders.map((o) => o.order)) === '[1,3,4]' && JSON.stringify(eveOrders.map((o) => o.order)) === '[2,5]', `each sees their own region's orders (${JSON.stringify([orders, eveOrders])})`);
  must(/313/.test(first.answer) && /64\.50?/.test(first.answer) && !/378/.test(first.answer), `Wes's answer is order 1 at 313.00 and order 4 at 64.50, and nothing of east's (${first.answer})`);
  must(/378/.test(eve.answer) && !/313/.test(eve.answer), `Eve's answer is order 5 at 378.00, and nothing of west's (${eve.answer})`);
  must(first.events.some((e) => e.type === 'tool' && e.name === 'explore_orders'), 'the first turn looks in orders');
  must(!/without (querying|looking|checking)|made (it|them|that) up|not? verif/i.test(next.answer) && !/[a-z]\.[A-Z]/.test(next.answer), `the follow-up doesn't call the first answer a guess, and its sentences are apart (${next.answer})`);
  must(/\b4\b/.test(next.answer) && /stove/i.test(next.answer), `the follow-up finds order 4 and its camp stove (${next.answer})`);
  const foreign = (turns, them, ids) => turns.flatMap((t) => t.events).filter((e) => e.type === 'tool' && e.phase === 'result' && new RegExp(`"order_id":[${ids}]\\b|"region":"${them}"`).test(e.summary));
  const leaks = [...foreign([first, next], 'east', '25'), ...foreign([eve], 'west', '134')];
  must(!leaks.length, `no lookup returns a row of the other region (${JSON.stringify(leaks)})`);
  const looks = (t) => t.events.filter((e) => e.type !== 'delta'), says = (t) => t.events.filter((e) => e.type === 'delta');

  // --- 1. The app -----------------------------------------------------------------------------
  await cf().waitForFunction(app, null, {timeout: 20000});
  await cf().evaluate((r) => window.orders(r), orders);
  await d.stage();
  await d.hideCursor();
  const n1 = d.say('n1', {wait: false});
  const opened = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 70, width: 640, height: 360}, ms: 3600, scale: 1});
  await d.sleep(3800);
  await opened;
  await d.label(cf().locator('.page thead th:last-child'), 'no totals', {tone: 'warn'});
  await n1;
  await d.clearLabels();

  // --- 2. Wes asks --------------------------------------------------------------------------------------
  const n2 = beat('n2');
  await n2.at(CUES.open); await cf().evaluate(() => window.openChat());
  await n2.at(CUES.ask);
  await cf().evaluate((q) => window.type(q, 1300), first.question);
  await cf().evaluate((e) => window.play(e, {ms: 3300}), looks(first));
  d.mark('lookups');
  await n2.said;
  const n3 = d.say('n3', {wait: false});
  await cf().evaluate((e) => window.play(e, {words: 1300}), says(first));
  must(await cf().evaluate(() => window.hit(['$313.00', '$313', '313', '$64.50', '$64.5', '64.5']) > 0), 'the answer shows 313 and 64.50');
  d.mark('answer');
  await n3;
  await cf().evaluate(() => window.fold());
  const kept = await cf().evaluate(() => document.querySelector('.log').innerHTML);

  // --- 3. Eve asks the same ---------------------------------------------------------------------------------
  await cut(async () => { await page('/eve', app); await cf().evaluate((r) => { window.orders(r); window.openChat(); }, eveOrders); });
  const n4 = beat('n4');
  await n4.at(CUES.eve);
  await cf().evaluate((q) => window.type(q, 1100), eve.question);
  await cf().evaluate((e) => window.play(e, {ms: 1900}), looks(eve));
  await cf().evaluate((e) => window.play(e, {words: 900}), says(eve));
  must(await cf().evaluate(() => window.hit(['$378.00', '$378', '378']) > 0), 'the answer shows 378');
  d.mark('east');
  await n4.said;

  // --- 4. Wes's follow-up -------------------------------------------------------------------------------------
  await cut(async () => { await page('/app', app); await cf().evaluate(([r, h]) => { window.orders(r); window.openChat(); document.querySelector('.log').innerHTML = h; }, [orders, kept]); });
  const n5 = beat('n5');
  await n5.at(CUES.next);
  await cf().evaluate((q) => window.type(q, 1200), next.question);
  await cf().evaluate((e) => window.play(e, {ms: 1400}), looks(next));
  await cf().evaluate(() => window.fold());
  await cf().evaluate((e) => window.play(e, {words: 900}), says(next));
  must(await cf().evaluate(() => window.hit(['Camp stove', 'Camp Stove', 'camp stove', 'stove']) > 0), 'the answer shows the stove');
  d.mark('follow-up');
  await n5.said;

  // --- 5. What is behind the panel ------------------------------------------------------------------------------
  await cut(() => page('/parts', () => typeof window.part === 'function'));
  const n6 = beat('n6');
  for (const [i, ms] of CUES.parts.entries()) { await n6.at(ms); await cf().evaluate((k) => window.part(k), i); }
  await n6.at(CUES.ours); await cf().evaluate(() => window.ours());
  d.mark('parts');
  await n6.said;
  await cut(() => page('/settings', marked));
  const n7 = beat('n7');
  for (const [i, lines] of [[0, 1], [2, 3, 4, 5], [2, 3]].entries()) { await n7.at(CUES.settings[i]); await light(...lines); }
  d.mark('settings');
  await n7.said;
  await cut(() => page('/program', marked));
  const n8 = beat('n8');
  await n8.at(CUES.call); await light(0);
  d.mark('one-call');
  await n8.said;

  // --- 6. Where it is kept -----------------------------------------------------------------------------------------
  await cut(async () => {
    await page('/sql', () => typeof window.consoleSet === 'function');
    await cf().evaluate((x) => window.consoleSet(x), {title: 'SQL Server · Shop', endpoint: "the shop's own database", action: 'sql-rows',
      request: `SELECT role, content\nFROM messages\nWHERE conversation_id = ${first.conversation}\nORDER BY id`});
  });
  const n9 = d.say('n9', {wait: false});
  await cf().evaluate(() => document.getElementById('run').click());
  await cf().waitForFunction(() => window.consoleRuns === 1, null, {timeout: 15000});
  const {rows} = await cf().evaluate(() => window.consoleLast);
  must(rows.map((r) => r.role).join() === 'user,assistant,user,assistant', `Wes's four messages are stored (${JSON.stringify(rows)})`);
  await d.frame([cf().locator('#reqText'), cf().locator('#res table')], {pad: 30, ms: 1000, max: 1.3});
  d.mark('messages');
  await n9;
  await d.sleep(500);
  d.mark('tagline');
}
