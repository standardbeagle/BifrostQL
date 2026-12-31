// front-doors: one continuous take on the stage's frame page.
//
//   1. psql lists orders, signed in as west; the same table read in SQL Server
//      beside it has more rows than psql showed.
//   2. The same order through GraphQL, redis-cli and OData.
//   3. One GraphQL mutation; the other three doors have the change at once.
//   4. Program.cs and the OData setting: how each door is added.
//   5. The tenant rule from the host's appsettings.json, then the east login
//      asking all four doors for a west order.
//
// Every command is run by its real client while the take records, and the take
// stops when an answer is not the one the narration claims.
import {onPage, showMain, sideFrame, split, stageClient, unsplit} from '../../../stage/take.mjs';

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

export default async function run(d) {
  const stage = stageClient(d);
  const {odata} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const show = (id) => cf().evaluate((i) => window.show(i), id);
  const who = (login) => cf().evaluate((l) => window.who(l), login);
  const put = (id, r) => cf().evaluate(([i, x]) => window.put(i, x), [id, r]);
  const ask = (door, user, command) => stage.act('door', {door, user, command});
  // The command appears, then its answer when the client is done.
  const type = async (door, user, command, hit) => {
    const pending = ask(door, user, command);
    const r0 = {cmd: door === 'odata' ? `curl -u ${user} '${odata}/${command}'` : command};
    await put(door, r0);
    const [r] = await Promise.all([pending, d.sleep(500)]);
    await put(door, {...r, hit});
    return r;
  };
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const hasDoors = () => typeof window.show === 'function';
  const doors = async (id, login) => { await showMain(d, at('/doors'), hasDoors, {cover: false}); await who(login); await show(id); };

  // --- 1. psql, and the table it is really reading ------------------------------------------
  await cf().waitForFunction(hasDoors, null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  await who('west');
  await show('psql');
  const n1 = d.say('n1', {wait: false});
  // Opens close on the prompt and draws back while the query runs.
  const opening = d.push(onPage(d, {x: 0, y: 0, width: 1280, height: 653}), {from: onPage(d, {x: 0, y: 0, width: 500, height: 255}), ms: 4500, scale: 1});
  const list = await type('psql', 'west', 'SELECT id, region, status FROM orders ORDER BY id;');
  must(/\(3 rows\)/.test(list.out), `psql shows west three orders (${list.out})`);
  await opening;
  await n1;

  await cut(async () => {
    await split(d, at('/sql'), 0.5);
    const side = await waitSide(d);
    await side.evaluate((c) => window.consoleSet(c), {title: 'SQL Server', endpoint: 'the Shop database', action: 'sql-rows',
      request: 'SELECT id, region, status FROM orders ORDER BY id'});
  });
  const n2 = d.say('n2', {wait: false});
  await d.sleep(200);
  await d.click(sideFrame(d).getByRole('button', {name: /^Run/}), {after: 100});
  await sideFrame(d).waitForFunction(() => window.consoleRuns === 1);
  must((await sideFrame(d).evaluate(() => window.consoleLast)).rows.length === 5, 'SQL Server holds five orders');
  await sideFrame(d).evaluate(() => { // the two rows psql did not list
    for (const tr of document.querySelectorAll('tr')) if ([...tr.cells].some((c) => c.textContent.trim() === 'east')) for (const c of tr.cells) c.classList.add('hit');
  });
  await d.hideCursor();
  await n2;

  // --- 2. GraphQL, redis-cli, OData ------------------------------------------------------------
  await cut(async () => { await unsplit(d); await show('graphql'); });
  const n3 = d.say('n3', {wait: false});
  const nested = (await type('graphql', 'west', NESTED, ['Ada Park', 'Trail tent', 'Headlamp'])).data.orders.data[0];
  must(nested.customers.name === 'Ada Park' && nested.order_items.data.length === 2, `order 1 nests Ada and two items (${JSON.stringify(nested)})`);
  await n3;

  await cut(() => show('redis'));
  const n4 = d.say('n4', {wait: false});
  const row = await type('redis', 'west', 'HGETALL orders:1');
  must(/"status"/.test(row.out) && /"open"/.test(row.out), `redis-cli reads order 1 (${row.out})`);
  await n4;

  await cut(() => show('odata'));
  const n5 = d.say('n5', {wait: false});
  must((await type('odata', 'west', FEED, ['"id":1', '"id":3', '"id":4'])).rows.length === 3, 'the OData feed has west\'s three orders');
  await n5;

  // --- 3. One change, every door ------------------------------------------------------------------
  const one = {
    psql: 'SELECT id, status FROM orders WHERE id = 1;', redis: 'HGETALL orders:1',
    odata: 'orders?$filter=id%20eq%201&$select=id,status', graphql: ORDER,
  };
  await cut(async () => { for (const id of Object.keys(one)) await put(id, {cmd: '', out: ''}); await show(''); });
  const n6 = d.say('n6', {wait: false});
  const asked = Date.now();
  const change = await type('graphql', 'west', 'mutation {\n  orders(update: { id: 1, status: "shipped" })\n}');
  must(change.data.orders === 1, 'the mutation changes order 1');
  for (const [i, id] of ['psql', 'redis', 'odata'].entries()) { // each answer as the voice names its client
    await d.sleep(Math.max(0, 3300 + i * 1100 - (Date.now() - asked)));
    must((await type(id, 'west', one[id], 'shipped')).out.includes('shipped'), `${id} answers shipped`);
  }
  await n6;
  await d.hold('payoff: every door has the change', 600);

  // --- 4. The rule, and the other region -------------------------------------------------------------
  await cut(() => showMain(d, at('/rule'), () => !!document.querySelector('[data-testid="rule"]'), {cover: false}));
  const n7 = d.say('n7', {wait: false});
  // The target sits in the top left corner, so the zoom keeps the file name and the start of the rule in the picture.
  await d.push(onPage(d, {x: 0, y: 0, width: 200, height: 80}), {ms: 7000, scale: 1.2});
  await n7;

  await cut(() => doors('', 'east'));
  const east = Date.now();
  const n8 = d.say('n8', {wait: false});
  const none = {psql: '(0 rows)', redis: '(empty array)', odata: '"value":[]', graphql: '"data": []'};
  for (const id of Object.keys(none)) {
    const r = await type(id, 'east', one[id], none[id]);
    must(r.out.includes(none[id]), `${id} has nothing for east (${r.out})`);
  }
  await d.sleep(Math.max(0, 5600 - (Date.now() - east))); // the voice turns to east's own orders
  const own = await type('psql', 'east', 'SELECT id, region, status FROM orders ORDER BY id;', 'east');
  must(/\(2 rows\)/.test(own.out) && /^\s*2 \| east/m.test(own.out) && /^\s*5 \| east/m.test(own.out), `psql lists east's orders 2 and 5 (${own.out})`);
  await n8;
  await d.hold('payoff: four empty answers', 700);

  // --- 5. Turning them on ----------------------------------------------------------------------------
  const program = () => showMain(d, at('/program'), () => !!document.querySelector('[data-mark="2"]'), {cover: false});
  const light = (i) => cf().evaluate((k) => window.mark(k), i);
  await cut(program);
  const setup = Date.now();
  const until = (ms) => d.sleep(Math.max(0, ms - (Date.now() - setup)));
  const n9 = d.say('n9', {wait: false});
  await until(1000);
  await light(0);
  await until(2000);
  await light(1);
  await until(4300);
  await cut(() => showMain(d, at('/odata-setting'), () => typeof window.mark === 'function' && !document.querySelector('[data-mark="2"]'), {cover: false}));
  await light(0);
  await until(6600);
  await cut(program);
  await light(2);
  await n9;
  await d.sleep(700);

  d.mark('tagline');
}

async function waitSide(d, ready = () => typeof window.consoleSet === 'function') {
  for (let i = 0; i < 200; i++) {
    const f = sideFrame(d);
    if (f && await f.evaluate(ready).catch(() => false)) return f;
    await d.sleep(100);
  }
  throw new Error('take: the side frame never loaded');
}
