// same-query-three-engines: one continuous take on the stage's frame page. One
// GraphQL request goes to the same shop on SQL Server, PostgreSQL and MySQL, and
// the answers are compared as text. The take stops when a claim does not hold.
//
//   1. The query by hand, once per database, run on each.
//   2. The two settings the one app was started with.
//   3. One request, sent on camera, three answers, the same bytes.
//   4. The SQL from each app's own log.
//   5. What the databases still decide, comparing text, and the filter for it.
import crypto from 'node:crypto';
import {showMain} from '../../../stage/take.mjs';
import {spoken} from '../../../stage/spoken.mjs';
import {esc, sqlHtml} from '../engines-page.mjs';

const REQUEST = `{
  orders(
    filter: {status: {_eq: "open"}}
    sort: [id_desc]
    limit: 10
  ) {
    data {
      id
      customers { name }
      order_items {
        data {
          quantity
          products { name }
        }
      }
    }
  }
}`;
const byName = (op) => `{ customers(filter: {name: {${op}: "ada park"}}) { data { name } } }`;

export default async function run(d) {
  const {stage, line, cut, must} = spoken(d, import.meta.url);
  const cf = () => d.cf();
  const ALL = [0, 1, 2];
  const engines = async (list, shown = ALL, request) => {
    await showMain(d, `${stage.base}/engines`, () => typeof window.panes === 'function', {cover: false});
    await cf().evaluate((l) => window.panes(...l), [list, request]);
    for (const k of shown) await reveal(k);
  };
  const reveal = (k) => cf().evaluate((i) => window.reveal(i), k);
  const fill = (k, pane) => cf().evaluate((a) => window.fill(...a), [k, pane]);
  const answer = (k, n = 0) => cf().evaluate((a) => window.answer(...a), [k, n]);
  const mark = (g) => cf().evaluate((x) => window.mark(x), g);
  const verdict = (...t) => cf().evaluate((x) => window.verdict(...x), t);
  const pre = (html, cls = '') => `<pre class="${cls}">${html}</pre>`;

  // --- What the film claims, measured before it is said ------------------------------------
  const hand = await stage.act('by-hand');
  must(hand.every((h) => h.ids.join() === '5,4,1'), `each hand-written query returns orders 5, 4, 1 (${JSON.stringify(hand.map((h) => h.ids))})`);
  const settings = await stage.act('settings');
  must(settings.map((s) => s.provider).join() === 'sqlserver,postgres,mysql' && settings.every((s) => !/Password=(?!•)/.test(s.connection)), 'three providers, no password shown');
  must(settings.every((s) => s.rest === settings[0].rest), 'every other setting is the same');

  // --- 1. By hand -----------------------------------------------------------------------------
  await engines(hand.map((h) => ({name: h.name, sub: 'written by hand', html: pre(sqlHtml(h.sql))})), [0]);
  await d.stage();
  await d.hideCursor();
  const opening = d.push({x: 0, y: 0, width: 1920, height: 1080}, {from: {x: 0, y: 0, width: 1060, height: 596}, ms: 3200, scale: 1});
  await d.sleep(350);
  d.mark('open');
  const n1 = line('n1');
  await opening;
  await n1.at('PostgreSQL', 500);
  await reveal(1);
  await n1.at('MySQL', 500);
  await reveal(2);
  await n1.done;
  const n2 = line('n2');
  await n2.at('brackets');
  await mark('quotes');
  await n2.at('ten rows');
  await mark('limit');
  await n2.done;

  // --- 2. Two settings -----------------------------------------------------------------------------
  const setting = (s) => ({name: s.name, sub: 'appsettings.json', html: pre(`{\n  "ConnectionStrings": {\n    "bifrost":\n      <i data-g="set">"${esc(s.connection.replace(/;(?=.)/g, ';\n       '))}"</i>\n  },\n  "BifrostQL": {\n    "Provider": <i data-g="set">"${esc(s.provider)}"</i>,\n    …\n  }\n}`, 'small')
    + `<div class="rest started later">dotnet BifrostQL.Host.dll<br>${esc(s.listening)}</div>`});
  await cut(() => engines(settings.map(setting)));
  const n3 = line('n3');
  await n3.at('three times', -300);
  for (const k of ALL) { await answer(k); await d.sleep(260); }
  await n3.done;
  const n4 = line('n4');
  await mark('set');
  await n4.done;

  // --- 3. One request, three answers -------------------------------------------------------------------
  await cut(() => engines(settings.map((s) => ({name: s.name, sub: 'the same app'})), ALL, REQUEST));
  const n5 = line('n5');
  await n5.done;
  const n6 = line('n6');
  await d.click(cf().getByRole('button', {name: 'Send'}), {after: 100});
  must(await cf().evaluate(() => window.sent === 1), 'Send was clicked');
  await d.hideCursor();
  const answers = await stage.act('ask', {query: REQUEST});
  const written = await stage.act('written');
  const sha = (t) => crypto.createHash('sha256').update(t).digest('hex').slice(0, 12);
  const first = JSON.parse(answers[0].text);
  must(!first.errors && first.data.orders.data.map((o) => o.id).join() === '5,4,1', `orders 5, 4, 1 (${answers[0].text.slice(0, 300)})`);
  must(answers.every((a) => a.text === answers[0].text), 'the three answers are the same bytes');
  await cf().evaluate(() => window.compact());
  await d.sleep(650);
  const rows = (text) => JSON.parse(text).data.orders.data.map((o) => `<div class="row"><b>Order ${o.id} · ${esc(o.customers.name)}</b><span>${o.order_items.data.map((i) => `${i.quantity} ${esc(i.products.name)}`).join(', ')}</span></div>`).join('');
  for (const k of ALL) {
    await fill(k, {sub: `SHA-256 ${sha(answers[k].text)}…`, html: rows(answers[k].text) + pre(esc(answers[k].text), 'raw')});
    await d.sleep(320);
  }
  await n6.done;
  const n7 = line('n7');
  await n7.at('byte for byte');
  await verdict('Identical, byte for byte', `${Buffer.byteLength(answers[0].text)} bytes each`);
  await n7.done;

  // --- 4. The SQL it wrote ----------------------------------------------------------------------------------
  const marks = ['[orders]', '"orders"', '`orders`'];
  must(!/bft_/.test(JSON.stringify(written)), 'no test database name on screen');
  const shown = written.map((w, i) => {
    const orders = w.statements.find((s) => s.table === 'orders');
    must(orders?.sql.includes(marks[i]), `each app logged its own SQL (${JSON.stringify(w).slice(0, 900)})`);
    return {orders, more: w.statements.filter((s) => s !== orders && s.table !== 'orders').map((s) => s.table)};
  });
  must(shown.every((s) => ['customers', 'order_items', 'products'].every((t) => s.more.includes(t))), `the customers and the items were read too (${JSON.stringify(shown.map((s) => s.more))})`);
  const broken = (sql) => sql.replace(/ (FROM|WHERE|ORDER BY|OFFSET|LIMIT) /g, '\n$1 ').replace(/,(?=\S)/g, ',\n  ');
  await cut(() => engines(written.map((w, i) => ({name: w.name, sub: 'from the log of BifrostQL',
    html: pre(sqlHtml(broken(shown[i].orders.sql))) + `<div class="rest">The same request also read:<br>${[...new Set(shown[i].more)].map(esc).join(', ')}</div>`}))));
  const n8 = line('n8');
  await n8.at('brackets', 300);
  await mark('quotes');
  await n8.done;

  // --- 5. Comparing text --------------------------------------------------------------------------------------
  const find = async (op) => (await stage.act('ask', {query: byName(op)})).map((a) => JSON.parse(a.text).data.customers.data.map((c) => c.name).join());
  const exact = await find('_eq'), ignoring = await find('_icontains');
  must(exact.join('|') === 'Ada Park||Ada Park', `lower case: SQL Server and MySQL find Ada Park, PostgreSQL finds nothing (${exact.join('|')})`);
  must(ignoring.every((n) => n === 'Ada Park'), `ignoring case, all three find Ada Park (${ignoring.join('|')})`);
  const result = (name) => name ? `<div class="found later">${esc(name)}</div>` : '<div class="none later">no rows</div>';
  const asked = (op) => pre(`name: {${op}:\n  "ada park"}`, 'big');
  await cut(() => engines(ALL.map((i) => ({name: settings[i].name, sub: 'customers, filtered by name',
    html: asked('_eq') + result(exact[i]) + `<div class="ask2 later">${asked('_icontains')}</div>` + result(ignoring[i])}))));
  const n9 = line('n9');
  await n9.at('on SQL Server');
  await answer(0);
  await n9.at('on MySQL');
  await answer(2);
  await n9.at('nothing on PostgreSQL');
  await answer(1);
  await n9.at('ignores case');
  for (const k of ALL) await answer(k, 1);
  await n9.at('find Ada Park');
  for (const k of ALL) await answer(k, 2);
  await n9.done;
  await d.hold('payoff: one app, three databases', 700);
  d.mark('tagline');
}
