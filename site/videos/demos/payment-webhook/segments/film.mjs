// payment-webhook: one continuous take on the stage's frame page.
//
//   1. Order 1 over GraphQL: open, while its payment waits at the provider; the glue teams build for it.
//   2. BifrostQL's settings: one webhook route; the shop's unique key; the host's whole Program.cs.
//   3. The shop's own SQL: the inbox's unique key and trigger, what it writes, and where a failure goes.
//   4. The stand-in sends the event: 200; the inbox row (and the rule that hides it), the payment, the order.
//   5. The same event again: a duplicate. A forged one: 401.
//   6. An event for an order that isn't there yet: kept with its error, which a retry doesn't repair;
//      once the order is there, the shop runs its own function again.
//
// Every answer, row and count is live; the take stops when one is not what the
// narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';
import {cuesOf} from '../cues.mjs';
import {HEIGHT} from '../pages.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const order = (id, fields = 'id status') => `{ orders(filter: {id: {_eq: ${id}}}) { data { ${fields} } } }`;
const ADAS = order(1, 'id status customers { name }');
const BOTH = '{ orders(filter: {id: {_in: [1, 6]}}) { data { id status customers { name } } } }';
const FIRST = ['evt_1001', '--order', '1', '--amount', '313.00'];
const FORGED = ['evt_9999', '--order', '4', '--amount', '64.50', '--secret', 'wrong'];
const EARLY = ['evt_1002', '--order', '6', '--amount', '64.50'];
const INBOX = 'SELECT delivery_id, processed_at IS NOT NULL AS processed, error\n  FROM webhook_inbox ORDER BY id;';
const PAYMENTS = 'SELECT order_id, amount FROM payments ORDER BY id;';
const ARRIVES = `mutation {
  orders(insert: {customer_id: 2, region: "east", status: "open"})
  order_items(insert: {order_id: 6, product_id: 2, quantity: 1})
}`;
const AGAIN = 'SELECT process_webhook(id) FROM webhook_inbox\n  WHERE source = \'stripe\' AND processed_at IS NULL;';

export default async function run(d) {
  const stage = stageClient(d);
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (p, fn) => showMain(d, `${stage.base}${p}`, `typeof window.${fn} === 'function'`, {cover: false});
  // Calls a function of the page on screen, and notes when its text runs past an edge of
  // the film's picture or a box lies over words that aren't its own. The take stops on
  // these at its end, so that one rehearsal finds them all.
  const unclear = [];
  const put = async (fn, ...args) => {
    await cf().evaluate(([f, a]) => window[f](...a), [fn, args]);
    await clear();
  };
  const clear = async () => {
    const wrong = await cf().evaluate((height) => {
      const PANELS = '.caption,.event,.box,.secret,.provider,section'; // these show when they are .on
      const shown = (e) => { const p = e.closest(PANELS); return !p || (p.classList.contains('on') && shown(p.parentElement)); };
      const hit = (a, b) => Math.min(a.right, b.right) - Math.max(a.left, b.left) > 1 && Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top) > 1;
      const texts = [], walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      for (let n = walk.nextNode(); n; n = walk.nextNode()) {
        if (!n.data.trim() || n.parentElement.closest('script,style') || !shown(n.parentElement)) continue;
        const r = document.createRange();
        r.selectNodeContents(n);
        for (const box of r.getClientRects()) if (box.width > 1) texts.push({n, box});
      }
      const name = (e) => e.textContent.trim().slice(0, 40), out = [];
      for (const {n, box} of texts) if (box.right > window.innerWidth - 10 || box.bottom > height) out.push(`past the edge: ${name(n)}`);
      const boxes = [...document.querySelectorAll(`${PANELS},.rule,.log,header,#c`)].filter((e) => shown(e) && e.textContent.trim() && e.getBoundingClientRect().width);
      for (const e of boxes) {
        const r = e.getBoundingClientRect();
        if (r.bottom > height) out.push(`past the edge: ${name(e)}`);
        for (const {n, box} of texts) if (!e.contains(n) && hit(r, box) && !(e.matches('.provider') && n.parentElement.matches('.event'))) out.push(`${name(e)} lies over ${name(n)}`);
        for (const o of boxes) if (o !== e && !o.contains(e) && !e.contains(o) && !o.matches('.provider') && !e.matches('.provider') && hit(r, o.getBoundingClientRect())) out.push(`${name(e)} touches ${name(o)}`);
      }
      return [...new Set(out)];
    }, HEIGHT);
    for (const w of wrong) if (!unclear.includes(w)) { unclear.push(w); console.log(`  not clear: ${w}`); }
  };
  // A settled picture: checked again, then marked (a screenshot in a rehearsal).
  const mark = async (name, ms = 400) => { await d.sleep(ms); await clear(); d.mark(name); };
  const beat = (id) => {
    const start = Date.now(), cue = cuesOf(id);
    const until = (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)));
    return {said: d.say(id, {wait: false}), at: (word, fraction, early = 0) => until(cue(word, fraction) - early),
      // Steps that stand on their own, each at its word, in the order the line says them.
      async each(steps) {
        const timed = steps.map(([word, fraction, step]) => [cue(word, fraction, {anywhere: true}), step]).sort((a, b) => a[0] - b[0]);
        for (const [ms, step] of timed) { await until(ms); await step(); }
      }};
  };

  const ask = async (query) => { const a = await stage.act('graphql', {query}); must(!a.errors, `GraphQL answers (${JSON.stringify(a)})`); return a; };
  // A query over orders, checked against [[id, status]]: {query, answer} for a page.
  const status = async (query, want) => {
    const answer = await ask(query), got = answer.data.orders.data.map((o) => [o.id, o.status]);
    must(JSON.stringify(got) === JSON.stringify(want), `${query} gives ${JSON.stringify(want)} (it gave ${JSON.stringify(got)})`);
    return {query, answer};
  };
  const onOrders = async (query, want, title = 'The shop, over GraphQL') => put('shop', {title, ...await status(query, want)});
  const check = async (sql, want) => {
    const {columns, rows} = await stage.act('sql', {sql});
    must(JSON.stringify(rows) === JSON.stringify(want), `${sql} gives ${JSON.stringify(want)} (it gave ${JSON.stringify(rows)})`);
    return {query: sql, columns, rows};
  };
  const table = async (sql, want, lit) => put('shop', {title: "The shop's PostgreSQL", ...await check(sql, want), lit});
  const counts = async (inbox, payments) => {
    const n = await stage.act('counts');
    must(n.inbox === inbox && n.payments === payments, `${inbox} inbox rows and ${payments} payments (${JSON.stringify(n)})`);
    await put('counts', n);
  };
  // The command as it runs; the answer stays off screen until answered().
  const send = async (args, want, log) => {
    await put('command', `node stand-in.mjs ${args.join(' ')}`);
    const r = await stage.act('send', {args});
    must(r.out.split('\n').pop() === want, `${args[0]} is answered ${want} (${r.out})`);
    must(log ? log.test(r.log) : !r.log, `the host logs ${log} (${r.log})`);
    return async (inbox, payments) => { await put('printed', r.out); await put('logged', r.log); await counts(inbox, payments); };
  };
  const NEW = '200 {"received":true}', DUPLICATE = '200 {"received":true,"duplicate":true}';
  const SEEN = /delivery already received; answered 200/;
  const DONE = ['evt_1001', 'true', ''], KEPT = ['evt_1002', 'false', 'There is no order 6'];

  // --- 1. Order 1, and the payment nobody told the shop about ---------------------------------------
  // The inbox is not in the GraphQL API: what the rule in section 4 claims.
  const hidden = await stage.act('graphql', {query: '{ webhook_inbox { data { delivery_id } } }'});
  must(/Cannot query field 'webhook_inbox'/.test(hidden.errors?.[0]?.message), `the inbox is hidden from GraphQL (${JSON.stringify(hidden)})`);
  const event = await stage.act('event', {args: FIRST});
  must(event.data.object.amount_total === 31300, 'the payment is 313 dollars');
  const {rule} = await stage.act('rule');
  must(rule === 'public.webhook_inbox { visibility: hidden }', `the rule hides the inbox (${rule})`);
  await show('/order', 'show');
  const open = await status(ADAS, [[1, 'open']]);
  must(open.answer.data.orders.data[0].customers.name === 'Ada Park', "order 1 is Ada Park's");
  await d.stage();
  await d.hideCursor();
  d.mark('open');
  const n1 = beat('n1');
  await put('show', open.query); // open on motion: the query types itself, the payment comes up
  await n1.at(/paid|pays|payment/i, 0.1);
  await put('pay', event);
  await d.sleep(900);
  await put('show', open.query, open.answer);
  await n1.at(/open/i, 0.6);
  await put('light');
  await put('say', 'Ada paid $313. Order 1: open');
  await mark('payment-waiting');
  await n1.said;
  const n2 = beat('n2');
  for (const [i, [word, fraction]] of [[/endpoint/i, 0.3], [/signature/i, 0.45], [/track|events/i, 0.6], [/save|fail/i, 0.8]].entries()) { await n2.at(word, fraction); await put('glue', i); }
  await mark('glue');
  await n2.said;

  // --- 2. One route in the settings -----------------------------------------------------------------
  await cut(async () => { await show('/config', 'mark'); await put('mark', 'all'); });
  const n3 = beat('n3');
  await n3.at(/endpoint/i, 0.35);
  await put('mark', 0);
  await put('tick', 0);
  await n3.at(/signature/i, 0.45);
  await put('mark', 1);
  await put('tick', 1);
  await put('secret');
  await mark('signature');
  await n3.at(/I\.D\./, 0.55);
  await put('mark', 2);
  await mark('event-id');
  await n3.at(/shop's own/i, 0.65, 500);
  await cut(async () => { await show('/sql', 'mark'); await put('mark', 0, 0); await put('mine', 0); });
  await mark('unique-key');
  await n3.at(/no webhook code/i, 0.85, 700);
  await cut(async () => { await show('/program', 'mark'); await put('say', 'No webhook code in the host'); });
  await mark('program');
  await n3.said;
  await d.hold('the whole Program.cs', 600);

  // --- 3. The shop's own SQL -------------------------------------------------------------------------
  await cut(async () => { await show('/sql', 'mark'); await put('mark', 0, 0); });
  const n4 = beat('n4');
  await put('say', 'BifrostQL writes the inbox row. Your trigger does the rest.');
  await n4.at(/transaction|trigger/i, 0.25);
  await put('mark', 0, 1);
  await mark('trigger');
  await n4.at(/updates/i, 0.4);
  await put('mark', 1, 0);
  await n4.at(/records/i, 0.5);
  await put('mark', 1, 1);
  await mark('trigger-writes');
  await n4.at(/When recording fails/i, 0.65);
  await put('mark', 2, 1);
  await mark('exception');
  await n4.at(/saves|error/i, 0.8);
  await put('mine', 1);
  await mark('keeps-failures');
  await n4.said;

  // --- 4. The event ------------------------------------------------------------------------------------
  await cut(async () => { await show('/desk', 'shop'); await onOrders(ADAS, [[1, 'open']], 'Order 1 before the event, over GraphQL'); await counts(0, 0); });
  const n5 = beat('n5');
  await n5.at(/sends|signs|script/i, 0.3);
  const first = await send(FIRST, NEW);
  await n5.at(/answers|200/i, 0.8);
  await first(1, 1);
  // One transaction: now() is the transaction's start, so the row, its handling and the payment carry the same time.
  const one = await stage.act('sql', {sql: 'SELECT i.received_at = i.processed_at AND i.received_at = p.paid_at AS same FROM webhook_inbox i, payments p;'});
  must(String(one.rows) === 'true', `the inbox row and the payment are one transaction (${JSON.stringify(one)})`);
  await mark('received');
  await n5.said;
  const n6 = beat('n6');
  await table(INBOX, [DONE], 0);
  await mark('inbox-row');
  await n6.at(/With this rule/, 0.2);
  await put('rule', rule);
  const ruled = Date.now();
  await mark('rule');
  await n6.at(/one payment/i, 0.6);
  await d.sleep(Math.max(0, 2600 - (Date.now() - ruled)));
  await table(PAYMENTS, [['1', '313.00']], 0);
  await put('say', 'One payment: $313.00');
  await mark('payment-row');
  await n6.at(/order 1/i, 0.85);
  await onOrders(ADAS, [[1, 'paid']]);
  await put('say', 'Order 1: paid');
  await mark('order-paid');
  await n6.said;
  await d.hold('order 1 is paid', 500);

  // --- 5. The same event again, then a forged one -----------------------------------------------------
  const n7 = beat('n7');
  await put('say');
  await table(PAYMENTS, [['1', '313.00']]);
  await n7.at(/again|same|retry/i, 0.2);
  const repeat = await send(FIRST, DUPLICATE, SEEN);
  await n7.at(/duplicate|200/i, 0.55);
  await repeat(1, 1);
  await put('say', 'Duplicate: nothing added');
  await mark('duplicate');
  await n7.at(/still|one payment/i, 0.75);
  await table(PAYMENTS, [['1', '313.00']], 0);
  await n7.said;
  await d.hold('the duplicate answer', 500);
  const n8 = beat('n8');
  await put('say');
  await n8.at(/forge|fake|wrong/i, 0.1);
  const forged = await send(FORGED, '401 (empty answer)', /refused 401 .*signature mismatch/);
  await mark('wrong-secret', 900);
  await n8.at(/BifrostQL answers|401/, 0.55);
  await forged(1, 1);
  await put('say', 'Wrong signature: 401, nothing stored');
  await mark('refused');
  await n8.at(/order 4|open/i, 0.8);
  await onOrders(order(4), [[4, 'open']]);
  await mark('order-4-open');
  await n8.said;
  await d.hold('order 4 is still open', 500);

  // --- 6. An event before its order --------------------------------------------------------------------
  const n9 = beat('n9');
  await put('say');
  await put('idle');
  await onOrders(order(6), []);
  await n9.at(/event|order/i, 0.1);
  const early = await send(EARLY, NEW);
  await n9.at(/200/, 0.3);
  await early(2, 1);
  await n9.at(/means|received/i, 0.45);
  await put('say', '200 means received, not processed');
  await mark('received-only');
  await n9.at(/row stays|reason|saying/i, 0.7);
  await table(INBOX, [DONE, KEPT], 1);
  await mark('kept');
  await n9.said;
  await d.hold('the row and its reason', 500);

  // The repair: one change at a time, each on screen for 1.5 s at least.
  let since = 0;
  const step = async (change) => { await d.sleep(Math.max(0, 1500 - (Date.now() - since))); await change(); since = Date.now(); };
  const n10 = beat('n10');
  const useless = await send(EARLY, DUPLICATE, SEEN);
  await n10.at(/duplicate/i, 0.4);
  await step(async () => { await useless(2, 1); await table(INBOX, [DONE, KEPT], 1); await put('say', "A retry doesn't repair the row"); });
  await mark('still-kept');
  await n10.said;
  await step(() => put('idle'));
  await put('say');
  since = 0;
  const n10b = beat('n10b');
  await n10b.at(/order exists/i, 0.05);
  await step(async () => {
    const arrived = await ask(ARRIVES);
    must(arrived.data.orders === 6, `the order that arrives is 6 (${JSON.stringify(arrived)})`);
    await put('quiet'); // nothing more comes from the provider
    await put('shop', {title: 'The order arrives, over GraphQL', query: ARRIVES, answer: arrived});
    await put('say', 'Now order 6 exists');
  });
  await mark('order-arrives');
  await n10b.at(/rerun|function/i, 0.4);
  await step(async () => { await put('shop', {title: "The shop's PostgreSQL", query: AGAIN}); await put('say', 'The shop reruns its own function'); });
  await mark('run-again');
  await n10b.at(/by hand/i, 0.6);
  await stage.act('sql', {sql: AGAIN});
  await counts(2, 2);
  await n10b.at(/error clears/i, 0.75);
  await step(async () => { await table(INBOX, [DONE, ['evt_1002', 'true', '']], 1); await put('below', {...await check(PAYMENTS, [['1', '313.00'], ['6', '64.50']]), lit: 1}); await put('say', 'The error is gone, the payment is recorded'); });
  await mark('error-cleared');

  // Both orders, as the last words say order 6 is paid.
  const last = await status(BOTH, [[1, 'paid'], [6, 'paid']]);
  await n10b.at(/order 6/i, 0.9, 400);
  await step(() => cut(async () => { await show('/order', 'show'); await put('end'); await put('show', last.query, last.answer); await put('light'); await put('say', 'Orders 1 and 6: paid'); }));
  await mark('payoff');
  await n10b.said;
  await d.sleep(600);
  // The last line starts over both orders; its end runs 0.6 s into the card.
  await beat('n11').said;

  must(!unclear.length, `every picture is clear (${unclear.join(' | ')})`);
  d.mark('tagline');
}
