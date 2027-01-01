// grpc-reflection: one continuous take on the stage's frame page.
//
//   1. The packing service, SQL Server's orders, and the service nobody writes; BifrostQL in its place.
//   2. The host: Program.cs's lines and the region rule.
//   3. grpcurl lists the calls, describes ordersRow, and the manifest holds its numbers.
//   4. Order 1 and order 2, as west.
//   5. The contract exported, the Python client built and run.
//   6. A new column, a restart, and ordersRow before and after.
//   7. The client built before it, run again.
//
// grpcurl, protoc, python, sqlcmd and every value are live; the take stops
// when an answer is not the one the narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  need: [1300, 2900], usual: [1500, 2200, 2800, 3500], bifrost: [200, 1900, 3700], setup: [500, 2500, 4600, 6800],
  list: [500, 2500, 4700, 5200, 5900], describe: [200, 2900, 4800, 7800], orders: [200, 1100, 2900, 3900, 4200, 4900],
  build: [300, 1900, 3300], client: [4300, 4900, 5700, 6800], change: [500, 2300, 3600, 6000], old: [200, 1100, 2000, 4600],
};
const SERVICE = 'bifrostql.BifrostQuery', ROW = 'bifrostql.ordersRow';

export default async function run(d) {
  const stage = stageClient(d);
  const {program, rule, grpc, manifest, numbers, claims, client} = await stage.state();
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
    return {said: d.say(id, {wait: false}), at: async (ms) => {
      const late = Date.now() - start - ms;
      if (late > 400) console.log(`${id}: ${late} ms late for its cue at ${ms}`);
      await d.sleep(Math.max(0, -late));
    }};
  };
  // The end of a beat: nothing on the page is cut off.
  const whole = async (what) => { await d.sleep(450); const cutOff = await js('overflow'); must(!cutOff.length, `${what}: ${cutOff} does not fit its pane`); d.mark(what); };
  const at = `localhost:${grpc}`;
  const grpcurl = (...args) => stage.act('grpcurl', {args});
  const ok = (r, what) => { must(r.status === 0, `${what}: exit ${r.status} ${r.err}`); return r; };
  const shell = async (command) => ok(await stage.act('shell', {command}), command);
  // {field: number} from grpcurl's description, and that description's lines with the numbers marked.
  const fields = (out) => Object.fromEntries([...out.matchAll(/(\w+) = (\d+);/g)].map(([, name, n]) => [name, Number(n)]));
  const message = (out, hit = () => true) => out.split('\n').map((l) => { const m = / (\w+) (= \d+);/.exec(l); return {out: l, hit: m && hit(m[1]) ? m[2] : undefined}; });
  const same = (a, b) => JSON.stringify(Object.entries(a).sort()) === JSON.stringify(Object.entries(b).sort());
  const index = (lines, needle) => { const i = lines.findIndex((l) => l.includes(needle)); must(i >= 0, `${needle} is on the page`); return i; };

  // --- 1. The service nobody writes ---------------------------------------------------------------
  await cf().waitForFunction(() => typeof window.step === 'function', null, {timeout: 20000});
  must(await cf().locator('#sql tr[data-id]').count() === 5, 'SQL Server holds five orders');
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: cf().locator('#packing'), ms: 3800, scale: 1}); // open on motion, out to the whole page
  d.mark('open');
  const n1 = beat('n1');
  await n1.at(CUES.need[0]);
  await js('step', 'need');
  await n1.at(CUES.need[1]);
  await js('step', 'sql');
  await whole('orders-in-sql');
  await n1.said;
  const n2 = beat('n2');
  for (const [i, name] of ['proto', 'service', 'queries', 'changes'].entries()) { await n2.at(CUES.usual[i]); await js('step', 'slot', name); }
  await whole('usually');
  await n2.said;
  const n3 = beat('n3');
  for (const [i, name] of ['bifrost', 'schema', 'served'].entries()) { await n3.at(CUES.bifrost[i]); await js('step', name); }
  await whole('bifrost');
  await n3.said;

  // --- 2. The host ----------------------------------------------------------------------------------
  const [listing, described] = [grpcurl(at, 'list', SERVICE), grpcurl(at, 'describe', ROW)];
  await cut('/setup');
  await js('put', 'program', program.map((s) => ({s})));
  const setting = {p: '"Metadata": [ ', s: `"${rule}" ]`};
  await js('put', 'settings', [{s: '"BifrostQL": {'}, setting]);
  const n4 = beat('n4');
  await n4.at(CUES.setup[0]);
  const grpcLines = ['AddBifrostGrpc', 'grpc.Port', 'grpc.Manifest'].map((s) => index(program, s));
  await js('lit', 'program', [...grpcLines, index(program, 'MapBifrostGrpcAsync')]);
  await n4.at(CUES.setup[1]);
  await js('lit', 'program', []);
  await js('lit', 'settings', [1]);
  await n4.at(CUES.setup[2]);
  await js('put', 'settings', [{s: '"BifrostQL": {'}, {...setting, hit: 'region'}]);
  await js('lit', 'settings', [1]);
  await n4.at(CUES.setup[3]);
  await js('lit', 'settings', []);
  await js('lit', 'program', [index(program, 'MapBifrostGrpcAsync')], 'key');
  await whole('setup');
  await n4.said;

  // --- 3. What the host describes ---------------------------------------------------------------------
  const calls = ok(await listing, 'list').out;
  const verbs = ['Get', 'List', 'Stream'].map((v) => index(calls.split('\n'), `.${v}orders`));
  const typed = (...rest) => [{p: '$ ', s: "grpcurl -plaintext -expand-headers -H 'authorization: Bearer ${WEST}' \\"}, {s: `    ${rest.join(' ')}`}];
  const short = (first, ...rest) => [{p: '$ ', s: `grpcurl … ${first} \\`}, ...rest.map((s) => ({s: `    ${s}`}))];
  must(claims['bifrost:tenant'] === 'west', 'the token says west');
  await cut('/list');
  const token = JSON.stringify(claims).replaceAll(':"', ': "').replaceAll(',', ', ');
  await js('put', 'token', [{s: token}]);
  const n5 = beat('n5');
  await n5.at(CUES.list[0]);
  const command = typed(at, 'list', SERVICE);
  await js('put', 'cli', [command[0], {...command[1], hit: at}]);
  await n5.at(CUES.list[1]);
  await js('put', 'token', [{s: token, hit: '"bifrost:tenant": "west"'}]);
  await n5.at(CUES.list[2]);
  await js('put', 'cli', [...command, {out: calls}]);
  for (let i = 0; i < 3; i++) { await n5.at(CUES.list[2 + i]); await js('lit', 'cli', verbs.slice(0, i + 1).map((v) => v + 2)); }
  await whole('list');
  await n5.said;

  const before = ok(await described, 'describe').out;
  must(fields(before).id === 2 && fields(before).status === 4 && Object.keys(fields(before)).length === 4, `id is 2, status is 4 (${before})`);
  must(same(fields(before), numbers), 'the manifest has the numbers the host describes');
  const first = grpcurl('-d', '{"id": 1}', at, `${SERVICE}/Getorders`), second = grpcurl('-d', '{"id": 2}', at, `${SERVICE}/Getorders`);
  await cut('/describe');
  const described2 = short(at, `describe ${ROW}`);
  const row = (name) => 2 + index(before.split('\n'), ` ${name} =`);
  const n6 = beat('n6');
  await js('put', 'cli', described2);
  await n6.at(CUES.describe[0]);
  await js('put', 'cli', [...described2, ...message(before, () => false)]);
  await n6.at(CUES.describe[1]);
  await js('lit', 'cli', [row('status')]);
  await whole('describe');
  await n6.at(CUES.describe[2]);
  await js('put', 'cli', [...described2, ...message(before)]);
  await js('put', 'manifest', manifest.map((s) => ({out: s, hit: /"number": \d+/.exec(s)?.[0]})));
  await n6.at(CUES.describe[3]);
  await js('show', 'manifest');
  await whole('manifest');
  await n6.said;

  // --- 4. Order 1 and order 2 ---------------------------------------------------------------------------
  const mine = ok(await first, 'order 1');
  must(same(JSON.parse(mine.out).row, {customerId: 1, id: 1, region: 'west', status: 'open'}), `west gets order 1 (${mine.out})`);
  const refused = await second;
  must(refused.status !== 0 && !refused.out && /Code: NotFound/.test(refused.err), `west's order 2 is not found (${refused.out}${refused.err})`);
  const theirs = JSON.parse(ok(await stage.act('grpcurl', {user: 'east', args: ['-d', '{"id": 2}', at, `${SERVICE}/Getorders`]}), 'order 2 for east').out).row;
  must(theirs.id === 2 && theirs.region === 'east', 'east gets order 2');
  const sql = await stage.act('orders', {columns: ['id', 'region', 'status']});
  must(sql.rows[1].join() === '2,east,shipped', `SQL Server has order 2, east's (${sql.rows[1]})`);
  await cut('/orders');
  const get = (id) => short(`-d '{"id": ${id}}' ${at}`, `${SERVICE}/Getorders`);
  const n7 = beat('n7');
  await n7.at(CUES.orders[0]);
  await js('put', 'cli', get(1));
  await js('order', 1, 'ok');
  await n7.at(CUES.orders[1]);
  const one = [...get(1), ...mine.out.split('\n').map((s) => ({out: s, hit: s.includes('"id"') ? '"id": 1' : undefined}))];
  await js('put', 'cli', one);
  await n7.at(CUES.orders[2]);
  await js('order', 2, 'on');
  await n7.at(CUES.orders[4]);
  await js('put', 'cli', [...one, ...get(2)]);
  await n7.at(CUES.orders[5]);
  await js('put', 'cli', [...one, ...get(2), {out: refused.err}]);
  await js('lit', 'cli', [0, 1, 2].map((i) => one.length + 2 + i), 'bad');
  // Building the client takes seconds: it starts here, and the next line shows it.
  const exported = ['grpcurl … -protoset-out bifrostql.protoset \\', `    ${at} describe ${SERVICE} > /dev/null`];
  const protoc = ['python -m grpc_tools.protoc \\', '    --descriptor_set_in=bifrostql.protoset \\', '    --python_out=. --grpc_python_out=. bifrostql.proto'];
  const lines = ([head, ...rest]) => [{p: '$ ', s: head}, ...rest.map((s) => ({s}))];
  const building = (async () => {
    must(same(await stage.act('built').then(Object.keys), ['client.py']), 'nothing is built yet');
    ok(await grpcurl('-protoset-out', 'bifrostql.protoset', at, 'describe', SERVICE), 'export');
    await shell(protoc.join('\n'));
    const files = await shell('ls *_pb2*.py');
    must(files.out === 'bifrostql_pb2.py\nbifrostql_pb2_grpc.py', `protoc wrote the client (${files.out})`);
    await shell('sha256sum client.py bifrostql_pb2.py bifrostql_pb2_grpc.py > built.sha256');
    return {files: files.out, built: await stage.act('built'), ran: await shell('python client.py')};
  })();
  building.catch(() => {});
  await whole('not-found');
  await n7.said;
  await d.hold('payoff: order 2 is not found', 1300);

  // --- 5. Priya's client --------------------------------------------------------------------------------------
  await cut('/build');
  const n8 = beat('n8');
  await n8.at(CUES.build[0]);
  await js('put', 'cli', lines(exported));
  await n8.at(CUES.build[1]);
  await js('put', 'cli', [...lines(exported), ...lines(protoc)]);
  await js('lit', 'cli', [2, 3, 4], 'key');
  const built = await building;
  const open = (await stage.act('orders', {columns: ['id', 'region', 'status']})).rows.filter(([, region, status]) => region === 'west' && status === 'open').map(([id]) => id);
  must(built.ran.out === '1\n4' && String(open) === '1,4', `the client prints west's open orders, 1 and 4 (${built.ran.out}; ${open})`);
  await n8.at(CUES.build[2]);
  await js('put', 'cli', [...lines(exported), ...lines(protoc), {p: '$ ', s: 'ls *_pb2*.py'}, {out: built.files}]);
  await js('lit', 'cli', [6, 7]);
  await whole('built');
  await n8.at(CUES.client[0]);
  await cut('/client');
  await js('put', 'code', client.map((s) => ({s})));
  await js('put', 'cli', [{p: '$ ', s: 'python client.py'}]);
  await n8.at(CUES.client[1]);
  await js('lit', 'code', [index(client, 'west = ')]);
  await n8.at(CUES.client[2]);
  await js('lit', 'code', [index(client, 'open_orders = '), index(client, 'filter=')]);
  await n8.at(CUES.client[3]);
  await js('put', 'cli', [{p: '$ ', s: 'python client.py'}, {out: built.ran.out}]);
  await js('lit', 'cli', [1, 2]);
  // The column and the restart take seconds: they start here, and the next line shows them.
  const t0 = Date.now();
  const added = stage.act('add-column');
  const restarted = added.then(() => stage.act('restart'));
  const redescribed = restarted.then(async ({ms}) => {
    const {out} = ok(await grpcurl(at, 'describe', ROW), 'describe again');
    console.log(`column, restart and describe: ${Date.now() - t0} ms (restart ${ms} ms)`);
    return out;
  });
  for (const p of [restarted, redescribed]) p.catch(() => {});
  await whole('client');
  await n8.said;
  await d.hold('payoff: the client prints 1 and 4', 700);

  // --- 6. A new column -------------------------------------------------------------------------------------------
  await cut('/change');
  await js('put', 'before', message(before, () => false));
  const n9 = beat('n9');
  await n9.at(CUES.change[0]);
  await js('put', 'sql', [{p: '1> ', s: (await added).cmd, hit: 'channel'}]);
  await n9.at(CUES.change[1]);
  const startHost = {p: '$ ', s: 'dotnet GrpcReflectionHost.dll'};
  await js('put', 'host', [startHost]);
  await js('put', 'host', [startHost, {out: (await restarted).listening}]);
  await js('lit', 'host', [1]);
  const after = await redescribed;
  must(same(fields(after), {...fields(before), channel: 5}), `channel is 5 and the other numbers stayed (${after})`);
  await n9.at(CUES.change[2]);
  await js('put', 'after', message(after, (name) => name === 'channel'));
  await js('lit', 'after', [index(after.split('\n'), ' channel =')]);
  await n9.at(CUES.change[3]);
  await js('put', 'before', message(before));
  await js('put', 'after', message(after));
  await js('lit', 'after', [index(after.split('\n'), ' channel =')]);
  const again = Promise.all([shell('sha256sum -c built.sha256'), shell('python client.py'), grpcurl('-d', '{"id": 1}', at, `${SERVICE}/Getorders`)]);
  again.catch(() => {});
  await whole('channel');
  await n9.said;

  // --- 7. The old client ---------------------------------------------------------------------------------------------
  await cut('/old');
  await js('put', 'contract', message(after, () => false));
  await js('lit', 'contract', [index(after.split('\n'), ' channel =')], 'key');
  const n10 = beat('n10');
  const check = {p: '$ ', s: 'sha256sum -c built.sha256'}, rerun = {p: '$ ', s: 'python client.py'};
  await n10.at(CUES.old[0]);
  await js('put', 'cli', [check]);
  const [sums, ran, now] = await again;
  must(sums.out === 'client.py: OK\nbifrostql_pb2.py: OK\nbifrostql_pb2_grpc.py: OK', `the client's files are the ones built before (${sums.out})`);
  must(JSON.stringify(await stage.act('built')) === JSON.stringify(built.built), 'no file of the client was written again');
  must(JSON.parse(ok(now, 'order 1 now').out).row.channel === 'web', 'the host sends the new column');
  must(ran.out === '1\n4', `the old client still prints 1 and 4 (${ran.out})`);
  await js('put', 'cli', [check, {out: sums.out}]);
  await js('lit', 'cli', [1, 2, 3], 'key');
  await n10.at(CUES.old[1]);
  await js('put', 'cli', [check, {out: sums.out}, rerun]);
  await n10.at(CUES.old[2]);
  await js('put', 'cli', [check, {out: sums.out}, rerun, {out: ran.out}]);
  await js('lit', 'cli', [5, 6]);
  await n10.at(CUES.old[3]);
  await js('lit', 'cli', [1, 2, 3, 5, 6]);
  await whole('old-client');
  await n10.said;
  await d.sleep(600);

  d.mark('tagline');
}
