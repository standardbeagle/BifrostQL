// receiver-down: one continuous take on the stage's frame page.
//
//   1. The orders table, and the warehouse that has to hear of every order (a drawing).
//   2. A drawing of the usual way: save, then call.
//   3. The host's appsettings.json: the marked table, the outbox, the webhook.
//   4. Sam ships order 5; the stand-in gets the signed event.
//   5. A batch that rolls back leaves order 1 open and the outbox as it was.
//   6. The stand-in stops. Sam ships order 1; row 3 waits and its attempts climb.
//   7. The stand-in starts again and order 1 arrives.
//   8. Order 4 arrives twice and is skipped once; where the retries end.
//
// Every answer, row, log line and time is live; the take stops when one is not
// what the narration claims. Two waits for the outbox's 5-second poll are left
// out of the film (demo.json, keep: wait-N to arrives-N), and a label on screen
// says how long each one was.
import {secs, showMain, stageClient} from '../../../stage/take.mjs';
import {cuesOf} from '../cues.mjs';
import {ORDER_1, ORDERS, OUTBOX_IDS, REQUEUE} from '../sql.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const ship = (id) => `mutation {\n  orders(update: { id: ${id}, status: "shipped" })\n}`;
const BATCH = `mutation { orders_batch(actions: [
  { update: { id: 1, status: "shipped" } }
  { insert: { customer_id: 999, region: "west", status: "open" } }
]) }`;
const REFUSED = 'Customer ID must match an existing Customers record.';
const RETRY = 'CDC webhook delivery failed (HttpRequestException); will retry.';
const DEFAULTS = 'Default: 72 hours and at least 10 failures, then it waits for you';

export default async function run(d) {
  const stage = stageClient(d);
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  // Calls a function of the page on screen, and stops the take when something is cut off.
  const put = async (fn, ...args) => {
    const over = await cf().evaluate(([f, a]) => {
      window[f](...a);
      const band = document.querySelector('#band.on'), floor = band ? band.getBoundingClientRect().top + 1 : 653;
      const range = document.createRange();
      return [...document.querySelectorAll('pre,table,h1,#ans,#band,#band *,main .l,#r,#ships')].filter((e) => {
        range.selectNodeContents(e);
        const b = range.getBoundingClientRect(), box = (e.closest('#right,#left,.s,#band') || document.body).getBoundingClientRect();
        return b.width > 0 && (b.right > box.right || b.bottom > (e.closest('#band') ? 653 : floor));
      }).map((e) => e.textContent.slice(0, 60));
    }, [fn, args]);
    must(!over.length, `everything fits the picture (${over.join(' | ')})`);
    if (fn === 'band' && args[0]) {
      const said = await cf().evaluate(() => [...document.getElementById('band').children].map((e) => e.textContent)), want = args[1].map((l) => (typeof l === 'string' ? l : Object.values(l)[0]));
      must(String(said) === String(want), `the band says ${want} (it says ${said})`);
    }
  };
  const show = (p, fn) => showMain(d, `${stage.base}${p}`, `typeof window.${fn} === 'function'`, {cover: false});
  // at(word): until the voice says it. skip(ms): that much of the take is cut out of the film, and the voice runs on over it.
  const beat = (id) => {
    const start = Date.now(), cue = cuesOf(id, d.sayDurs?.[id]), ended = d.say(id, {wait: false}).then(() => Date.now());
    ended.catch(() => {}); // the take's own error is the one to report
    let cutOut = 0;
    const left = (ms) => Math.max(0, ms + cutOut - (Date.now() - start));
    return {at: (word) => d.sleep(left(cue(word))), left, cue, skip: (ms) => { cutOut += ms; }, said: async () => { const end = await ended; await d.sleep(Math.max(0, end + cutOut - Date.now())); }};
  };
  const mark = async (name) => { await d.sleep(350); d.mark(name); };

  // --- The desk: Sam's request, the outbox, the stand-in ------------------------------------------------
  const copies = (s, key) => s.warehouse.split(`  key ${key}  `).length - 1;
  const row = (s, id) => { const r = s.rows.find(([i]) => i === String(id)); return r && {payload: JSON.parse(r[1]), attempts: Number(r[2]), dispatched: r[3]}; };
  const look = () => stage.act('desk');
  const draw = async (s, {words, ...opts} = {}) => { await put('rows', s.columns, s.rows, opts); await put('warehouse', s.warehouse, s.up, words); return s; };
  const sync = async (opts) => draw(await look(), opts);
  // Keeps the desk live until `ms` have passed and `done(state)` holds.
  const follow = async (ms, done = () => true, opts = {}, limit = 15000) => {
    for (const t = Date.now(); ;) {
      const s = await sync(opts);
      if (Date.now() - t >= ms && done(s)) return s;
      must(Date.now() - t < ms + limit, `the desk gets there (${JSON.stringify(s)})`);
      await d.sleep(120);
    }
  };
  const write = async (id) => {
    const r = await stage.act('write', {query: ship(id)});
    must(r.status === 200 && r.text === `{"data":{"orders":${id}}}`, `order ${id} is saved (${JSON.stringify(r)})`);
    await put('answer', `HTTP ${r.status} ${r.text}`, `answered in ${r.ms} ms, measured in this take`);
    return r;
  };
  // Waits off the film for the stand-in to print event `key`, and says on screen how long that was.
  const wait = async (name, key, n) => {
    d.mark(`wait-${name}`);
    const t = Date.now();
    for (let s = await look(); copies(s, key) < 1; s = await look()) { must(Date.now() - t < 15000, `event ${key} arrives`); await d.sleep(80); }
    await put('band', 'cut', [`Cut: ${secs(Date.now() - t + 250)} of waiting left out`, {small: 'BifrostQL looks in the outbox every 5 seconds'}]);
    await d.sleep(250);
    d.mark(`arrives-${name}`);
    n.skip(Date.now() - t);
  };
  const clock = (text) => Date.parse(`2000-01-01T${text}Z`);

  // --- 1. The orders, and who has to hear of them ----------------------------------------------------------
  const orders = await stage.act('sql', {sql: ORDERS});
  must(JSON.stringify(orders.rows) === JSON.stringify([['1', 'Ada Park', 'open'], ['2', 'Ben Ortiz', 'shipped'], ['3', 'Chloe Webb', 'shipped'], ['4', 'Ada Park', 'open'], ['5', 'Ben Ortiz', 'open']]),
    `the shop has five orders, and order 1 is Ada Park's (${JSON.stringify(orders.rows)})`);
  await show('/orders', 'rows');
  await put('rows', ORDERS, orders.columns, orders.rows);
  await put('hide');
  await d.sleep(500);
  await d.stage();
  await d.hideCursor();
  d.mark('open');
  await put('reveal'); // the film opens on motion
  const n1 = beat('n1');
  await n1.at(/orders table/);
  await put('rows', ORDERS, orders.columns, orders.rows, {lit: {1: 'lit'}});
  await n1.at(/warehouse/);
  await put('warehouse');
  await n1.at(/every order/);
  await put('ships');
  await n1.at(/goes down/);
  await put('down');
  await mark('down');
  await n1.said();

  // --- 2. The usual way ----------------------------------------------------------------------------------------
  await cut(() => show('/usual', 'step'));
  const n2 = beat('n2');
  for (const [word, step] of [[/save the order/, 'save'], [/call the warehouse/, 'call'], [/never gets/, 'fail'], [/order is saved/, 'saved'], [/never hears/, 'lost'], [/unless/, 'retries']]) {
    await n2.at(word);
    await put('step', step);
  }
  await mark('lost');
  await n2.said();

  // --- 3. The settings --------------------------------------------------------------------------------------------
  await cut(() => show('/config', 'frame'));
  const n3 = beat('n3');
  await n3.at(/One setting/);
  await put('frame', 0);
  await mark('marked-table');
  await n3.at(/your outbox/);
  await put('frame', 1);
  await mark('outbox-rule');
  await n3.at(/address/);
  await put('frame', 2);
  await mark('webhook');
  await n3.said();
  await d.sleep(n3.left(12000));

  // --- 4. Order 5, the warehouse is up ------------------------------------------------------------------------------
  await cut(async () => {
    await show('/desk', 'band');
    const s = await sync();
    must(s.up && !s.rows.length && !/POST/.test(s.warehouse), `the stand-in is up and nothing has happened (${JSON.stringify(s)})`);
  });
  const n4 = beat('n4');
  await n4.at(/stand-in/);
  await put('look', true);
  await mark('stand-in');
  await n4.at(/Sam marks/);
  await put('look', false);
  await put('ask', ship(5));
  await n4.at(/shipped/);
  const five = await write(5);
  let s = await sync({lit: {1: 'wait'}});
  must(row(s, 1)?.payload.id === 5 && row(s, 1).payload.status === 'shipped', `outbox row 1 is order 5's (${JSON.stringify(s.rows)})`);
  await d.sleep(700);
  await wait('5', 1, n4);
  s = await follow(0, (x) => row(x, 1).dispatched !== 'NULL', {lit: {1: 'lit'}});
  must(copies(s, 1) === 1 && /key 1 {2}id 5 {2}status shipped\n {2}signature verified, 200$/.test(s.warehouse), `order 5 arrives and verifies (${s.warehouse})`);
  await n4.at(/verifies/);
  await put('band', 'good', ['Signature verified. Key 1 is outbox row 1.']);
  await sync({lit: {1: 'lit'}, words: [['key 1'], ['id 5'], ['signature verified']]});
  await mark('order-5');
  await n4.said();
  await d.sleep(500);

  // --- 5. One transaction? ----------------------------------------------------------------------------------------------
  await cut(async () => { await show('/batch', 'outbox'); await put('ask', BATCH); });
  const n5 = beat('n5');
  await n5.at(/ships order 1/);
  await put('ask', BATCH, [['{ update: { id: 1, status: "shipped" } }']]);
  await n5.at(/doesn't exist/);
  await put('ask', BATCH, [['{ update: { id: 1, status: "shipped" } }'], ['customer_id: 999', 'bad']]);
  const batch = JSON.parse((await stage.act('write', {query: BATCH})).text);
  must(batch.data.orders_batch === null && batch.errors.length === 1 && batch.errors[0].message === REFUSED, `the batch is refused (${JSON.stringify(batch)})`);
  await n5.at(/rolls back/);
  await put('answer', batch.errors[0].message);
  await mark('refused');
  const one = await stage.act('sql', {sql: ORDER_1}), ids = await stage.act('sql', {sql: OUTBOX_IDS});
  must(String(one.rows) === '1,open', `order 1 is still open (${one.rows})`);
  must(ids.rows.length === 1 && ids.rows[0][0] === '1', `the outbox has nothing new (${JSON.stringify(ids.rows)})`);
  await n5.at(/stays open/);
  await put('order', one.columns, one.rows);
  await n5.at(/outbox/);
  await put('outbox', ids.columns, ids.rows);
  await mark('rolled-back');
  await n5.said();
  await d.sleep(500);

  // --- 6. The warehouse goes down ------------------------------------------------------------------------------------------
  await cut(async () => {
    await show('/desk', 'band');
    await put('ask', ship(5));
    await put('answer', `HTTP 200 ${five.text}`, `answered in ${five.ms} ms, measured in this take`);
    await sync();
  });
  const n6 = beat('n6');
  await n6.at(/stop/);
  await stage.act('stop');
  s = await sync();
  must(!s.up && /stopped$/.test(s.warehouse), `the stand-in is stopped (${s.warehouse})`);
  await mark('stopped');
  await n6.said();

  const n7 = beat('n7');
  await n7.at(/ships/);
  await put('ask', ship(1));
  await n7.at(/order 1/);
  const ada = await write(1);
  must(ada.ms < 1500 && !(await sync({lit: {3: 'wait'}})).up, `the save doesn't wait for the warehouse (${ada.ms} ms)`);
  await put('band', 'good', [{big: `HTTP 200 ${ada.text}   ${ada.ms} ms`}]);
  await mark('saved');
  await n7.at(/Row 3/);
  s = await look();
  must(String(s.rows.map(([id]) => id)) === '1,3' && row(s, 3).payload.id === 1 && row(s, 3).dispatched === 'NULL', `order 1's event waits as row 3 (${JSON.stringify(s.rows)})`);
  await put('band', 'good', ['ID 2 was used up by the rolled-back batch']);
  await draw(s, {lit: {3: 'wait'}});
  await mark('row-3');
  await n7.said();
  await follow(700, undefined, {lit: {3: 'wait'}});

  const n8 = beat('n8');
  const climbing = {lit: {3: 'wait'}, hot: ['3', 'attempts']};
  const before = row(await sync(climbing), 3).attempts;
  s = await follow(n8.left(n8.cue(/the log/)), (x) => x.log.length > 0, climbing);
  must(s.log.at(-1) === RETRY, `the log says it will retry (${s.log.at(-1)})`);
  await put('band', 'log', ["the host's log", {code: s.log.at(-1)}]);
  await mark('retrying');
  s = await follow(2200, (x) => row(x, 3).attempts >= Math.max(3, before + 2), climbing);
  must(row(s, 3).dispatched === 'NULL' && copies(s, 3) === 0, 'row 3 still waits');
  await mark('attempts');
  await n8.said();

  // --- 7. The warehouse is back --------------------------------------------------------------------------------------------------
  const n9 = beat('n9');
  await put('band', '');
  await n9.at(/restart/);
  await stage.act('start');
  s = await follow(0, (x) => copies(x, 3) === 1 && row(x, 3).dispatched !== 'NULL', {lit: {3: 'wait'}});
  const times = s.warehouse.match(/^([\d:.]+) listening on \d+\n([\d:.]+) POST \/warehouse\n {2}key 3 {2}id 1 {2}status shipped\n {2}signature verified, 200$/);
  must(times, `order 1 arrives after the restart (${s.warehouse})`);
  const after = clock(times[2]) - clock(times[1]);
  must(after >= 0 && after < 3000, `it arrives within the film's short waits (${after} ms)`);
  await put('band', 'good', [`Arrived ${secs(after)} after the restart, measured in this take`, {small: 'short waits for this film; by default up to 5 minutes after a long outage'}]);
  await draw(s, {lit: {3: 'lit'}});
  await n9.at(/key 3/);
  await sync({lit: {3: 'lit'}, hot: ['3', 'id'], words: [['key 3', 'warn'], ['id 1'], ['status shipped'], ['signature verified']]});
  await mark('arrived');
  await d.sleep(2700);
  await n9.said();
  s = await look();
  must(copies(s, 3) === 1, 'order 1 arrived once');

  // --- 8. Twice, and the end of the retries ---------------------------------------------------------------------------------------------
  await put('band', '');
  await stage.act('hang-up');
  await put('ask', ship(4));
  await sync();
  const n10 = beat('n10');
  await write(4);
  await sync({lit: {4: 'wait'}});
  await d.sleep(600);
  await wait('4', 4, n10);
  await sync({lit: {4: 'wait'}});
  await n10.at(/hangs up/);
  s = await follow(0, (x) => x.warehouse.includes('hung up before answering'), {lit: {4: 'wait'}});
  await draw(s, {lit: {4: 'wait'}, words: [['hung up before answering', 'bad']]});
  await mark('first-copy');
  await n10.at(/skips/);
  s = await follow(0, (x) => copies(x, 4) === 2 && row(x, 4).dispatched !== 'NULL', {lit: {4: 'wait'}});
  must(/key 4 {2}id 4 {2}status shipped\n {2}signature verified, kept\n {2}hung up before answering\n[\d:.]+ POST \/warehouse\n {2}key 4 {2}id 4 {2}status shipped\n {2}signature verified\n {2}seen before, skipped, 200$/.test(s.warehouse),
    `the second copy has the same key and is skipped (${s.warehouse})`);
  await put('band', 'good', ['The same event again, the same key: seen before']);
  await draw(s, {lit: {4: 'lit'}, words: [['hung up before answering', 'bad'], ['seen before, skipped', 'warn']]});
  await mark('seen-before');
  await n10.at(/By default/);
  await put('band', 'limit', [DEFAULTS]);
  await mark('limit');
  await n10.at(/requeues/);
  await put('band', 'limit', [DEFAULTS, {sql: REQUEUE}]);
  await mark('requeue');
  await n10.said();
  await d.sleep(600);

  // The last line is spoken over Ada's order and the event that arrived for it; its end runs onto the card.
  const n11 = beat('n11');
  await put('band', '');
  s = await sync({lit: {3: 'lit'}, hot: ['3', 'id'], words: [['key 3', 'warn'], ['id 1'], ['status shipped']]});
  must(copies(s, 3) === 1 && row(s, 3).dispatched !== 'NULL', "Ada's event is still the one that arrived");
  await mark('payoff');
  await n11.said();

  d.mark('tagline');
}
