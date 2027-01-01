// redis-clients: one continuous take on the stage's frame page.
//
//   1. SQL Server's price, the label printed from a Redis copy, and the copy.
//   2. BifrostQL in front of the same database.
//   3. Its Redis port in the host's settings; the printer's new address and login.
//   4. redis-cli reads the price; SQL Server changes it; redis-cli reads again.
//   5. The region rule, and the same MGET as west and as east.
//   6. What this port refuses.
//   7. The Redis container is stopped, and the label still gets its price.
//
// redis-cli, sqlcmd and every value are live; the take stops when an answer
// is not the one the narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  open: [900, 4700, 8300, 9800], path: [600], setup: [800, 4300, 6200], read: [300, 2700, 7700, 10300], change: [1200, 5300],
  rule: [2900, 4600, 6900, 10400], west: [200, 3200, 4100, 4700, 5600], east: [200, 1000, 2700, 3500, 4300, 6100],
  limits: [600, 4500, 6700, 7600], gone: [1100, 3700, 4700],
};

export default async function run(d) {
  const stage = stageClient(d);
  const {program, rule, logins, server, version, resp, copyPort} = await stage.state();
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
  const west = (command) => stage.act('redis', {user: 'west', command});
  const P = `127.0.0.1:${resp}> `;

  // --- 1. The table and the copy ------------------------------------------------------------------
  await cf().waitForFunction(() => typeof window.price === 'function', null, {timeout: 20000});
  must((await cf().locator('tr[data-id="1"]').innerText()).includes('259.00'), 'SQL Server has the new price');
  // GET products:1, whoever answers it: one row, and the price in it.
  const KEY = 'GET products:1';
  const tent = (answer, price, who) => must(answer.out === JSON.stringify(`{"id":1,"name":"Trail tent","price":${price}}`), `${who} answers ${price} (${answer.out})`);
  const old = await stage.act('copy', {command: KEY});
  tent(old, '249.00', 'the copy');
  await js('put', 'copy', [{p: `127.0.0.1:${copyPort}> `, s: KEY}, {out: old.out, hit: '249.00'}]);
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: cf().locator('#sql'), ms: 3800, scale: 1}); // open on motion, out to the whole page
  d.mark('open');
  const n1 = beat('n1');
  await n1.at(CUES.open[0]);
  await js('printed');
  await n1.at(CUES.open[1]);
  await js('lit', 'copy', [1], 'bad');
  await n1.at(CUES.open[2]);
  await js('price');
  await n1.at(CUES.open[3]);
  await js('sub', 'copy', 'on the Redis server the copy job fills');
  await whole('stale');
  await n1.said;

  // --- 2. In front of the database ---------------------------------------------------------------------------
  await cut('/path');
  must(await cf().locator('#printer .label strong').innerText() === '$249.00', 'the label has the old price');
  const n2 = beat('n2');
  await n2.at(CUES.path[0]);
  await js('bifrost');
  await d.sleep(500);
  d.mark('bifrost');
  await n2.said;

  // --- 3. The port, the address and the login ----------------------------------------------------------------------
  await cut('/setup');
  await js('put', 'program', program.map((s) => ({s})));
  await js('put', 'settings', [{s: `"ConnectionStrings": { "bifrost": "${server};…" },`}, {s: '"BifrostQL": { "Metadata": ['},
    {s: `  "${rule}"`}, {s: '] },'}, {s: `"Resp": { "Port": ${resp}, … "Logins": [`}, ...logins.map((s, i) => ({s: `  ${s}${i ? ' ] }' : ','}`}))]);
  const line = (needle) => { const i = program.findIndex((l) => l.includes(needle)); must(i >= 0, `Program.cs has ${needle}`); return i; };
  const n3 = beat('n3');
  await n3.at(CUES.setup[0]);
  await js('lit', 'settings', [4]);
  await js('lit', 'program', [line('AddBifrostResp'), line('o.Port')]);
  await whole('port');
  await n3.at(CUES.setup[1]);
  await cut('/path');
  await js('bifrost');
  await n3.at(CUES.setup[2]);
  await js('address');
  await d.sleep(500);
  d.mark('address');
  await n3.said;

  // --- 4. The price, twice ---------------------------------------------------------------------------------
  await cut('/price');
  const now = await stage.act('read-price');
  must(now.out === '259.00', `SQL Server holds 259 (${now.out})`);
  await js('put', 'sql', [{p: '1> ', s: now.cmd}, {out: now.out}]);
  const shell = [{p: '$ ', s: 'redis-cli --version'}, {out: version}];
  const signIn = (user) => ({p: '$ ', s: `redis-cli --tls -h 127.0.0.1 -p ${resp} --user ${user}`});
  await js('put', 'cli', shell);
  must(/^redis-cli 7\./.test(version), `the client is redis-cli (${version})`);
  const first = await west(KEY);
  tent(first, '259.00', 'BifrostQL');
  const n4 = beat('n4');
  await n4.at(CUES.read[0]);
  await js('put', 'cli', [...shell, signIn('west')]);
  await js('lit', 'cli', [2], 'key');
  await n4.at(CUES.read[1]);
  await js('put', 'cli', [...shell, signIn('west'), {p: P, s: first.cmd, hit: 'products:1'}]);
  await n4.at(CUES.read[2]);
  const read = [...shell, signIn('west'), {p: P, s: first.cmd}, {out: first.out, hit: '259.00'}];
  await js('put', 'cli', read);
  await js('lit', 'cli', [4]);
  await n4.at(CUES.read[3]);
  await js('lit', 'sql', [1]);
  await whole('read-259');
  await n4.said;

  const n5 = beat('n5');
  const change = await stage.act('price', {price: '239.00'});
  must(/1 row/.test(change.out), `SQL Server took the price (${change.out})`);
  await n5.at(CUES.change[0]);
  await js('put', 'sql', [{p: '1> ', s: change.cmd, hit: '239.00'}, {out: change.out}]);
  await js('lit', 'cli', []);
  const second = await west(KEY);
  tent(second, '239.00', 'the same command');
  await n5.at(CUES.change[1]);
  await js('put', 'cli', [...read, {p: P, s: second.cmd}, {out: second.out, hit: '239.00'}]);
  await js('lit', 'cli', [6]);
  await whole('read-239');
  await n5.said;
  await d.hold('payoff: the new price, no copy', 500);

  // --- 5. One command, two logins --------------------------------------------------------------------------------
  const three = 'MGET orders:1 orders:2 orders:3';
  const holds = (out, ids, login) => {
    const lines = out.split('\n');
    must(lines.length === 3 && lines.every((l, i) => (ids.includes(i + 1) ? l.includes(`\\"id\\":${i + 1},`) && l.includes(login) : l === `${i + 1}) (nil)`)),
      `${login} gets orders ${ids} and nil for the rest (${out})`);
  };
  await cut('/orders');
  const n6 = beat('n6');
  await n6.at(CUES.rule[0]);
  await js('region', 'west');
  await n6.at(CUES.rule[1]);
  await js('region', 'east');
  await n6.at(CUES.rule[2]);
  await js('region', '');
  await js('rule');
  await n6.at(CUES.rule[3]);
  await js('login');
  await whole('rule');
  await n6.said;

  const n7 = beat('n7');
  const mine = await west(three);
  holds(mine.out, [1, 3], 'west');
  await n7.at(CUES.west[0]);
  await js('put', 'west', [{p: P, s: three}]);
  await n7.at(CUES.west[1]);
  await js('put', 'west', [{p: P, s: three}, {out: mine.out}]);
  await js('lit', 'west', [1]);
  await n7.at(CUES.west[2]);
  await js('lit', 'west', [2], 'key');
  await n7.at(CUES.west[3]);
  await js('lit', 'west', [3]);
  await n7.at(CUES.west[4]);
  await js('lit', 'west', [2], 'key');
  await js('order', 2);
  await whole('west');
  await n7.said;

  const n8 = beat('n8');
  const theirs = await stage.act('redis', {user: 'east', command: three});
  holds(theirs.out, [2], 'east');
  await n8.at(CUES.east[0]);
  await js('lit', 'west', []);
  await js('order', 0);
  await js('sub', 'east', 'signed in as east');
  await js('login', 'east');
  await n8.at(CUES.east[1]);
  await js('put', 'east', [{p: P, s: three}]);
  await n8.at(CUES.east[2]);
  await js('put', 'east', [{p: P, s: three}, {out: theirs.out}]);
  await js('lit', 'east', [1], 'key');
  await n8.at(CUES.east[3]);
  await js('lit', 'east', [2]);
  await n8.at(CUES.east[4]);
  await js('lit', 'east', [3], 'key');
  const nobody = await stage.act('redis', {user: 'east', command: 'GET orders:999'});
  must(nobody.out === '(nil)', `an order that isn't there is nil too (${nobody.out})`);
  await n8.at(CUES.east[5]);
  await js('lit', 'east', [1, 3], 'key');
  await js('lit', 'west', [2], 'key');
  await whole('east');
  await n8.said;
  await d.hold('payoff: the rule decided', 500);

  // --- 6. What it does not do ----------------------------------------------------------------------------------------
  await cut('/limits');
  const n9 = beat('n9');
  const shown = [];
  const refusals = [];
  for (const [command, answer] of [['SET products:1 {"price":1}', /write commands are disabled/], ['EXPIRE products:1 60', /unknown command 'EXPIRE'/],
    ['SUBSCRIBE prices', /unknown command 'SUBSCRIBE'/]]) {
    if (!refusals.length) { await n9.at(CUES.limits[0]); await js('put', 'cli', [{p: P, s: command}]); }
    const refused = await west(command);
    must(answer.test(refused.out), `${command} is refused (${refused.out})`);
    refusals.push(refused);
    await n9.at(CUES.limits[refusals.length]);
    shown.push({p: P, s: command}, {out: refused.out});
    await js('put', 'cli', shown);
    await js('lit', 'cli', [shown.length - 1], 'bad');
  }
  await whole('limits');
  await n9.said;

  // --- 7. Without the copy ---------------------------------------------------------------------------------------------
  const last = await west(KEY);
  tent(last, '239.00', 'the label');
  await cut('/path');
  await js('bifrost');
  await js('address');
  await stage.act('stop-redis'); // throws while anything still answers on the copy's port
  const n10 = beat('n10');
  await n10.at(CUES.gone[0]);
  await js('label', JSON.parse(JSON.parse(last.out)).price.toFixed(2));
  await n10.at(CUES.gone[1]);
  await js('gone', 'job');
  await n10.at(CUES.gone[2]);
  await js('gone', 'redis');
  await d.sleep(500);
  d.mark('live-label');
  await n10.said;
  await d.sleep(600);

  d.mark('tagline');
}
