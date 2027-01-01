// many-doors-one-lock: one continuous take on the stage's frame page.
//
//   1. Four doors, the rule forgotten on one, and BifrostQL in front of them.
//   2. Priya and the four clients.
//   3. The email column, the logins' regions, and the two rule lines.
//   4. GraphQL and psql without the email, asked for it straight.
//   5. The email guessed at through a sort and a filter.
//   6. redis-cli and grpcurl on the same customer.
//   7. The orders: grpcurl's three of SQL Server's five, then east's order 2,
//      read and deleted by west through redis-cli.
//
// Every request goes to the real door through its own client; the take stops
// when an answer is not the one the narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  doors: [2800, 3600, 4300, 4900], open: [5900, 8200, 9800], clients: [4500, 4850, 5200, 5550], rules: [900, 2700, 6400, 8000],
  graphql: [150, 1600, 2900, 3700], psql: [900, 2900, 4300], guess: [5600, 7300, 8200],
  ada: [600, 1400, 3200], orders: [2700, 3500, 5600], order: [1200, 2900, 4200, 5100, 6000], del: [150, 2700, 5400, 7300], four: [200, 1000],
};

export default async function run(d) {
  const stage = stageClient(d);
  const {rules, logins, redis} = await stage.state();
  const cf = () => d.cf();
  const js = (name, ...args) => cf().evaluate(([n, a]) => window[n](...a), [name, args]);
  const cut = async (page) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await showMain(d, `${stage.base}${page}`, () => document.readyState === 'complete', {cover: false}); }
    finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  // The end of a beat: nothing on the page is cut off.
  const whole = async (what) => { await d.sleep(350); const cutOff = await js('overflow'); must(!cutOff.length, `${what}: ${cutOff} does not fit its pane`); d.mark(what); };
  const ask = (door, command) => stage.act(door, {command});
  const PROMPT = {psql: 'bifrost=> ', redis: `127.0.0.1:${redis}> `, grpc: '$ ', graphql: ''};
  const line = (door, s, hit) => ({p: PROMPT[door], s, hit});
  const noEmail = (door, {cmd, ...answer}) => // the question may name one; the answer may not
    must(!/@example\.com/.test(JSON.stringify(answer)), `${door} gives no email (${JSON.stringify(answer)})`);
  // A question the door must refuse; its answer as the film shows it.
  const refused = async (door, command, says) => {
    const r = await ask(door, command);
    const out = r.refusal ?? r.out ?? '';
    must(says.test(out) && !r.data?.customers, `${door} refuses ${JSON.stringify(command)} (${out || JSON.stringify(r.data)})`);
    noEmail(door, r);
    return {cmd: r.cmd, out};
  };
  const POLICY = /not permitted by authorization policy/;
  const NO_COLUMN = /column "email" does not exist/;

  // --- 1. Four doors ------------------------------------------------------------------------
  await cf().waitForFunction(() => typeof window.leak === 'function', null, {timeout: 20000});
  const before = await stage.act('tables');
  must(before.customers.rows.length === 3 && before.customers.rows.every((r) => /@example\.com$/.test(r[2])) && before.orders.rows[1].join() === '2,east,shipped',
    `SQL Server holds the emails and east's order 2 (${JSON.stringify(before)})`);
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 240, y: 40, width: 800, height: 400}, ms: 3800, scale: 1}); // open on motion, out to the whole page
  d.mark('open');
  const n1 = beat('n1');
  for (let i = 0; i < 4; i++) { await n1.at(CUES.doors[i]); await js('on', i); }
  await n1.at(CUES.open[0]);
  await js('rules');
  await n1.at(CUES.open[1]);
  await js('leak');
  await d.sleep(500);
  d.mark('leak');
  await n1.at(CUES.open[2]);
  await js('bifrost');
  await d.sleep(500);
  d.mark('bifrost');
  await n1.said;

  // --- 2. Priya ------------------------------------------------------------------------------------------
  const n2 = beat('n2');
  await js('priya');
  for (let i = 0; i < 4; i++) { await n2.at(CUES.clients[i]); await js('client', i); }
  await d.sleep(500);
  d.mark('priya');
  await n2.said;

  // --- 3. Two lines ----------------------------------------------------------------------------------------
  await cut('/rules');
  const settings = [{s: '"Logins": ['}, ...logins.map((l, i) => ({s: `  { "User": "${l.User}", "Tenant": "${l.Tenant}" }${i < logins.length - 1 ? ',' : ''}`})),
    {s: '], "BifrostQL": { "Metadata": ['}, {s: `  ${JSON.stringify(rules[0])},`}, {s: `  ${JSON.stringify(rules[1])}`}, {s: '] }'}];
  await js('put', 'settings', settings);
  const n3 = beat('n3');
  await n3.at(CUES.rules[0]);
  await js('light', 'customers', 'on-email');
  await n3.at(CUES.rules[1]);
  await js('light', 'customers');
  await js('lit', 'settings', [1, 2], 'key');
  await whole('logins');
  await n3.at(CUES.rules[2]);
  await js('light', 'customers', 'on-email');
  await js('lit', 'settings', [4]);
  await whole('rule-1');
  await n3.at(CUES.rules[3]);
  await js('light', 'customers');
  await js('lit', 'settings', [5]);
  await whole('rule-2');
  await n3.said;

  // --- 4. GraphQL and psql -----------------------------------------------------------------------------
  const refusal = await refused('graphql', '{ customers { data { id name email } } }', POLICY);
  const names = await ask('graphql', '{ customers { data { id name } } }');
  must(names.data?.customers?.data.map((r) => r.name).join() === 'Ada Park,Ben Ortiz,Chloe Webb', `GraphQL gives three names (${JSON.stringify(names)})`);
  noEmail('graphql', names);
  await cut('/graphql');
  const n4 = beat('n4');
  await n4.at(CUES.graphql[0]);
  await js('put', 'graphql', [{s: refusal.cmd, hit: 'email'}]);
  await n4.at(CUES.graphql[1]);
  const said = [{s: refusal.cmd}, {out: refusal.out}];
  await js('put', 'graphql', said);
  await js('lit', 'graphql', [1], 'bad');
  await whole('graphql-refused');
  await n4.at(CUES.graphql[2]);
  await js('put', 'graphql', [...said, {s: ' '}, {s: names.cmd}]);
  await n4.at(CUES.graphql[3]);
  await js('put', 'graphql', [...said, {s: ' '}, {s: names.cmd}, ...names.data.customers.data.map((r) => ({out: JSON.stringify(r)}))]);
  await js('lit', 'graphql', [4, 5, 6]);
  await whole('graphql-names');
  await n4.said;

  const all = await ask('psql', 'SELECT * FROM customers ORDER BY id;');
  must(/^\s*id\s*\|\s*name\s*$/m.test(all.out) && /\(3 rows\)/.test(all.out), `psql shows id and name (${all.out})`);
  noEmail('psql', all);
  const gone = await refused('psql-refused', 'SELECT name, email FROM customers;', NO_COLUMN);
  await cut('/psql');
  const n5 = beat('n5');
  await js('put', 'psql', [line('psql', all.cmd)]);
  await n5.at(CUES.psql[0]);
  const everything = [line('psql', all.cmd), {out: all.out}];
  await js('put', 'psql', everything);
  await js('lit', 'psql', [1]);
  await n5.at(CUES.psql[1]);
  await js('put', 'psql', [...everything, line('psql', gone.cmd, 'email')]);
  await n5.at(CUES.psql[2]);
  await js('put', 'psql', [...everything, line('psql', gone.cmd), {out: gone.out}]);
  const last = all.out.split('\n').length + 2;
  await js('lit', 'psql', [last], 'bad');
  await whole('psql');
  await n5.said;

  // --- 5. Guessing ------------------------------------------------------------------------------------------
  const guesses = {
    psql: [await refused('psql-refused', 'SELECT id FROM customers ORDER BY email;', NO_COLUMN),
      await refused('psql-refused', "SELECT id FROM customers WHERE email = 'ben@example.com';", NO_COLUMN)],
    graphql: [await refused('graphql', '{ customers(sort: [email_asc]) { data { id } } }', POLICY),
      await refused('graphql', '{ customers(filter: { email: { _eq: "ben@example.com" } }) { data { id } } }', POLICY)],
  };
  await cut('/guess');
  const n6 = beat('n6');
  const asked = {psql: [], graphql: []};
  for (const i of [0, 1]) { // the sort is there from the start, then the filter, on both doors
    if (i) await n6.at(CUES.guess[0]);
    for (const door of ['psql', 'graphql']) {
      asked[door].push(line(door, guesses[door][i].cmd, i ? 'ben@example.com' : (door === 'psql' ? 'ORDER BY email' : 'email_asc')));
      await js('put', door, asked[door]);
    }
  }
  for (const [i, door] of ['psql', 'graphql'].entries()) {
    await n6.at(CUES.guess[i + 1]);
    await js('put', door, guesses[door].flatMap((g) => [line(door, g.cmd), {out: g.out}]));
    await js('lit', door, [1, 3], 'bad');
  }
  await whole('guess');
  await n6.said;
  await d.hold('payoff: no guessing either', 400);

  // --- 6. redis-cli and grpcurl ---------------------------------------------------------------------------------
  const ada = await ask('redis', 'GET customers:1');
  must(ada.out === JSON.stringify('{"id":1,"name":"Ada Park"}'), `redis-cli gives id and name (${ada.out})`);
  const row = await ask('grpc', {method: 'bifrostql.BifrostQuery/Getcustomers', data: '{"id": 1}'});
  must(JSON.stringify(JSON.parse(row.out)) === '{"row":{"id":1,"name":"Ada Park"}}', `grpcurl gives id and name (${row.out})`);
  await cut('/fields');
  const n7 = beat('n7');
  await js('put', 'redis', [line('redis', ada.cmd)]);
  await js('put', 'grpc', [line('grpc', row.cmd)]);
  await n7.at(CUES.ada[0]);
  await js('put', 'redis', [line('redis', ada.cmd), {out: ada.out, hit: 'Ada Park'}]);
  await n7.at(CUES.ada[1]);
  await js('put', 'grpc', [line('grpc', row.cmd), {out: row.out, hit: 'Ada Park'}]);
  await n7.at(CUES.ada[2]);
  await js('lit', 'redis', [1]);
  await js('lit', 'grpc', row.out.split('\n').flatMap((l, i) => (/^ {4}/.test(l) ? [i + 1] : [])));
  await whole('ada');
  await n7.said;

  // --- 7. The other region ----------------------------------------------------------------------------------------
  const list = await ask('grpc', {method: 'bifrostql.BifrostQuery/Listorders', jq: '.rows[] | {id, region, status}'});
  const got = list.out.split('\n').map((l) => JSON.parse(l));
  must(got.map((r) => r.id).join() === '1,3,4' && got.every((r) => r.region === 'west'), `grpcurl gets west's three orders (${list.out})`);
  must(before.orders.rows.map((r) => r[1]).join() === 'west,east,west,west,east', 'SQL Server holds three west orders and two east');
  await cut('/grpc-orders');
  const n8 = beat('n8');
  await js('put', 'grpc', [line('grpc', list.cmd)]);
  await n8.at(CUES.orders[0]);
  await js('light', 'orders', 'on-west');
  await n8.at(CUES.orders[1]);
  await js('light', 'orders', 'on-east');
  await n8.at(CUES.orders[2]);
  await js('put', 'grpc', [line('grpc', list.cmd), {out: list.out}]);
  await js('lit', 'grpc', [1, 2, 3]);
  await js('light', 'orders', 'on-west');
  await whole('three-orders');
  await n8.said;

  const [hidden, none] = [await ask('redis', 'GET orders:2'), await ask('redis', 'GET orders:999')];
  must(hidden.out === '(nil)' && none.out === hidden.out, `order 2 looks like order 999 (${hidden.out}, ${none.out})`);
  const own = await ask('redis', 'GET orders:1');
  must(/west/.test(own.out), `west reads its own order (${own.out})`);
  await cut('/redis-orders');
  const n9 = beat('n9');
  await js('put', 'redis', [line('redis', own.cmd)]);
  await js('order', 1);
  const both = [line('redis', own.cmd), {out: own.out}];
  await n9.at(CUES.order[0]);
  await js('put', 'redis', both);
  await js('lit', 'redis', [1]);
  await n9.at(CUES.order[1]);
  both.push(line('redis', hidden.cmd));
  await js('put', 'redis', both);
  await js('order', 2);
  await n9.at(CUES.order[2]);
  both.push({out: hidden.out});
  await js('put', 'redis', both);
  await js('lit', 'redis', [3]);
  await n9.at(CUES.order[3]);
  both.push(line('redis', none.cmd));
  await js('put', 'redis', both);
  await js('lit', 'redis', [3]);
  await n9.at(CUES.order[4]);
  both.push({out: none.out});
  await js('put', 'redis', both);
  await js('lit', 'redis', [3, 5]);
  await whole('nil');
  await n9.said;
  await d.hold('payoff: the same nil', 400);

  const regions = Promise.all([ask('psql', 'SELECT id, region FROM orders ORDER BY id;'), ask('graphql', '{ orders { data { id region } } }')]);
  const n10 = beat('n10');
  const del = await ask('redis', 'DEL orders:2');
  must(del.out === '(integer) 0', `the delete touches no row (${del.out})`);
  await js('order', 0);
  await n10.at(CUES.del[0]);
  await js('put', 'redis', [...both, line('redis', del.cmd)]);
  await n10.at(CUES.del[1]);
  await js('put', 'redis', [...both, line('redis', del.cmd), {out: del.out}]);
  await js('lit', 'redis', [7]);
  // Read again from SQL Server after the delete: all the rows, and the query the film shows.
  const after = await stage.act('tables');
  must(JSON.stringify(after) === JSON.stringify(before), `SQL Server's rows did not change (${JSON.stringify(after)})`);
  const still = await stage.act('sqlcmd', {command: 'SELECT id, region, status FROM orders WHERE id = 2;'});
  must(/^2\s+east\s+shipped$/.test(still.out), `SQL Server still has order 2 (${still.out})`);
  await n10.at(CUES.del[2]);
  await cut('/after');
  await js('put', 'redis', [line('redis', del.cmd), {out: del.out}]);
  await js('put', 'sql', [{p: '1> ', s: still.cmd}]);
  await n10.at(CUES.del[3]);
  await js('put', 'sql', [{p: '1> ', s: still.cmd}, {out: still.out}]);
  await js('lit', 'sql', [1]);
  await whole('still-there');
  await n10.said;

  // --- 8. The region rule in the other two clients -------------------------------------------------------------
  const [inPsql, inGraphql] = await regions;
  must((inPsql.out.match(/^\s*\d+ \| \w+/gm) || []).map((l) => l.replace(/\s/g, '')).join() === '1|west,3|west,4|west', `psql gives west's orders (${inPsql.out})`);
  must(inGraphql.data?.orders?.data.map((r) => `${r.id}${r.region}`).join() === '1west,3west,4west', `GraphQL gives west's orders (${JSON.stringify(inGraphql)})`);
  await cut('/both');
  const n11 = beat('n11');
  await js('put', 'psql', [line('psql', inPsql.cmd)]);
  await js('put', 'graphql', [line('graphql', inGraphql.cmd)]);
  await n11.at(CUES.four[0]);
  await js('put', 'psql', [line('psql', inPsql.cmd), {out: inPsql.out}]);
  await js('lit', 'psql', [3, 4, 5]);
  await n11.at(CUES.four[1]);
  await js('put', 'graphql', [line('graphql', inGraphql.cmd), ...inGraphql.data.orders.data.map((r) => ({out: JSON.stringify(r)}))]);
  await js('lit', 'graphql', [1, 2, 3]);
  await whole('all-four');
  await n11.said;

  await d.sleep(600);

  d.mark('tagline');
}
