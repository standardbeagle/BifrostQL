// front-doors: one continuous take on the stage's frame page.
//
//   1. The shop's integrations as a map (map-page.mjs): one database, four
//      tools, the glue each one usually gets, and what goes wrong with it.
//      Then one BifrostQL service in its place.
//   2. Its config: the host's own appsettings.json.
//   3. The four tools as real clients, signed in as west.
//   4. One GraphQL mutation; the other three have the change at once.
//   5. The config's one region rule, seen from the east login.
//   6. Program.cs: how the extra doors are added.
//
// The map is a drawing. From the config on, every command is run by its real
// client while the take records, and the take stops when an answer is not the
// one the narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const ORDER = '{ orders(filter: { id: { _eq: 1 } }) { data { id status } } }';
const NESTED = `{
  orders(filter: { id: { _eq: 1 } }) {
    data {
      id
      status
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
const FEED = 'orders?$select=id,region,status';

// When each thing the voice names appears, in ms after its line starts (config
// and program: then the marked lines). Read from the recorded voice's captions.
const CUES = {
  tools: [1700, 2500, 3300, 4600], glue: [300, 1500, 3700, 5600], rules: 1500, ship: 5600, bifrost: 300,
  config: [[2200, 0], [3800, 1], [8000, 2], [9600, 3, 4]], list: 4200, odata: 3200, shipped: [2600, 3300, 4200], own: 6300,
  program: [[700, 0, 1], [4300, 2]],
};

export default async function run(d) {
  const stage = stageClient(d);
  const {odata, psql} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const show = (id) => cf().evaluate((i) => window.show(i), id);
  const who = (login) => cf().evaluate((l) => window.who(l), login);
  const put = (id, r) => cf().evaluate(([i, x]) => window.put(i, x), [id, r]);
  const ask = (door, user, command) => stage.act('door', {door, user, command});
  // The command appears, then its answer when the client is done.
  const type = async (door, user, command, hit, shell) => {
    const pending = ask(door, user, command);
    const r0 = {shell, cmd: door === 'odata' ? `curl -u ${user} '${odata}/${command}'` : command};
    await put(door, r0);
    const [r] = await Promise.all([pending, d.sleep(500)]);
    await put(door, {...r, shell, hit});
    return r;
  };
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const hasDoors = () => typeof window.show === 'function';
  const doors = async (id, login) => { await showMain(d, at('/doors'), hasDoors, {cover: false}); await who(login); await show(id); };

  // A beat's cues, in ms after its line starts.
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const page = (path, ready) => showMain(d, at(path), ready, {cover: false});
  const light = (...marks) => cf().evaluate((ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(Number(l.dataset.mark ?? -1)))), marks);

  // --- 1. The map: four tools, their glue, and one service instead -----------------------------
  await cf().waitForFunction(() => typeof window.bifrost === 'function', null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  const n1 = beat('n1');
  const opened = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: cf().locator('.db > b'), ms: 2900, scale: 1});
  for (const [i, ms] of CUES.tools.entries()) { await n1.at(ms); await cf().evaluate((k) => window.tool(k), i); }
  await opened;
  await n1.said;
  const n2 = beat('n2');
  for (const [i, ms] of CUES.glue.entries()) { await n2.at(ms); await cf().evaluate((k) => window.glue(k), i); }
  await n2.said;
  const n3 = beat('n3');
  await n3.at(CUES.rules);
  await cf().evaluate(() => window.rules());
  await n3.at(CUES.ship);
  await cf().evaluate(() => window.ship());
  await n3.said;
  await d.hold('the copies still say open', 500);
  const n4 = beat('n4');
  await n4.at(CUES.bifrost);
  await cf().evaluate(() => window.bifrost());
  await n4.said;

  // --- 2. The one config ------------------------------------------------------------------------
  await cut(() => page('/config', () => !!document.querySelector('[data-mark="4"]')));
  const n5 = beat('n5');
  for (const [ms, ...marks] of CUES.config) { await n5.at(ms); await light(...marks); }
  await n5.said;

  // --- 3. The four tools, signed in as west --------------------------------------------------------
  await cut(() => doors('psql', 'west'));
  const n6 = beat('n6');
  await put('psql', {shell: psql});
  await n6.at(CUES.list);
  const list = await type('psql', 'west', 'SELECT id, region, status FROM orders ORDER BY id;', 'west', psql);
  must(/\(3 rows\)/.test(list.out), `psql shows west three orders (${list.out})`);
  await n6.said;

  await cut(() => show('graphql'));
  const n7 = d.say('n7', {wait: false});
  const nested = (await type('graphql', 'west', NESTED, ['Ada Park', 'Trail tent', 'Headlamp'])).data.orders.data[0];
  must(nested.customers.name === 'Ada Park' && JSON.stringify(nested.order_items.data.map((i) => [i.quantity, i.products.name])) === JSON.stringify([[1, 'Trail tent'], [2, 'Headlamp']]), `order 1 nests Ada and two items (${JSON.stringify(nested)})`);
  await n7;

  await cut(() => show('redis'));
  const n8 = beat('n8');
  const row = await type('redis', 'west', 'HGETALL orders:1', 'open');
  must(/"status"/.test(row.out) && /"open"/.test(row.out), `redis-cli reads order 1 (${row.out})`);
  await n8.at(CUES.odata);
  await cut(() => show('odata'));
  must((await type('odata', 'west', FEED, ['"id":1', '"id":3', '"id":4'])).rows.length === 3, 'the OData feed has west\'s three orders');
  await n8.said;

  // --- 4. One change, every door ------------------------------------------------------------------
  const one = {
    psql: 'SELECT id, status FROM orders WHERE id = 1;', redis: 'HGETALL orders:1',
    odata: 'orders?$filter=id%20eq%201&$select=id,status', graphql: ORDER,
  };
  const clear = async () => { for (const id of Object.keys(one)) await put(id, {cmd: '', out: ''}); };
  await cut(async () => { await clear(); await show(''); });
  const n9 = beat('n9');
  const change = await type('graphql', 'west', 'mutation {\n  orders(update: { id: 1, status: "shipped" })\n}');
  must(change.data.orders === 1, 'the mutation changes order 1');
  for (const [i, id] of ['psql', 'redis', 'odata'].entries()) { // each answer as the voice names its client
    await n9.at(CUES.shipped[i]);
    must((await type(id, 'west', one[id], 'shipped')).out.includes('shipped'), `${id} answers shipped`);
  }
  await n9.said;
  await d.hold('payoff: every door has the change', 600);

  // --- 5. The region rule, from the other login ----------------------------------------------------
  await cut(async () => { await doors('', 'east'); await clear(); }); // west's answers go
  const n10 = beat('n10');
  const none = {psql: '(0 rows)', redis: '(empty array)', odata: '"value":[]', graphql: '"data": []'};
  for (const id of Object.keys(none)) {
    const r = await type(id, 'east', one[id], none[id]);
    must(r.out.includes(none[id]), `${id} has nothing for east (${r.out})`);
  }
  await n10.at(CUES.own); // the voice turns to east's own orders
  const own = await type('psql', 'east', 'SELECT id, region, status FROM orders ORDER BY id;', 'east');
  must(/\(2 rows\)/.test(own.out) && /^\s*2 \| east/m.test(own.out) && /^\s*5 \| east/m.test(own.out), `psql lists east's orders 2 and 5 (${own.out})`);
  await n10.said;
  await d.hold('payoff: only their own orders', 500);

  // --- 6. Turning them on ----------------------------------------------------------------------------
  await cut(() => page('/program', () => !!document.querySelector('[data-mark="2"]')));
  const n11 = beat('n11');
  for (const [ms, ...marks] of CUES.program) { await n11.at(ms); await light(...marks); }
  await n11.said;
  await d.sleep(600);

  d.mark('tagline');
}
