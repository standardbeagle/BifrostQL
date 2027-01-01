// delete-history-too: one continuous take on the stage's frame page.
//
// Dev Rao is deleted through the API, yet his row and his old addresses stay
// in SQL Server until the `retain` rule's purge pass takes them. Ada can't go
// while orders point at her. The film moves the delete dates back in SQL and
// says so. Pass lines are the host's own log. The take stops when an answer is
// not what the voice says.
import {beat, consoleIn, cut, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const DANA = {name: 'Dana', role: 'manager', color: '#39c5cf'}, PETRA = {name: 'Petra', role: 'purge_admin', color: '#e3b341'};
const PEOPLE = 'SELECT id, name, email, deleted_at FROM customers ORDER BY id';
const TRAIL = 'SELECT entity_id, op, actor, LEFT(before, 60) AS before, LEFT(after, 60) AS after FROM dbo.__history ORDER BY id';

// Before the recording starts: Dev's account and its change of address, made
// through the API, and the first answer, which the film opens on.
export const setup = async (d) => {
  const act = (query) => stageClient(d).act('graphql-dana', {query});
  must(Number((await act('mutation { customers(insert: { name: "Dev Rao", email: "dev.old@example.com" }) }')).data?.customers) === 4, 'Dev is customer 4');
  must(Number((await act('mutation { customers(update: { id: 4, email: "dev@example.com" }) }')).data?.customers) === 4, 'with a new address');
  return consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request: 'SELECT id, name, email FROM customers ORDER BY id'}, {width: 1000});
};

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const cf = () => d.cf();
  const main = consoleIn(d, cf);
  const ask = (caller, request, more = {}) => ({title: 'GraphQL', endpoint: 'POST /graphql', caller, action: `graphql-${caller.name.toLowerCase()}`, request, ...more});
  const sql = (request, more = {}) => ({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request, ...more});
  const settings = () => cut(d, () => showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark]'), {cover: false}));
  const consoleBack = (c) => cut(d, async () => { await showMain(d, page, () => typeof window.consoleSet === 'function', {cover: false}); await main.set(c); });
  const light = (i) => cf().evaluate((k) => window.mark(k), i);
  const table = () => cf().locator('#res table').first();
  const act = (query, who = 'dana') => stage.act(`graphql-${who}`, {query});
  const pass = async (want) => {
    const a = await main.click();
    must(a.text?.includes(want), `the pass logs "${want}" (${JSON.stringify(a)})`);
  };
  const log = {title: 'Terminal', endpoint: 'the host, restarted', action: 'pass', text: true};

  must(d.prep.rows.length === 4, 'four customers');
  await main.open();
  const n1 = beat(d, 'n1');
  await n1.at(4300);
  await main.set(ask(DANA, 'mutation {\n  customers(delete: { id: 4 })\n}', {hero: {path: 'data.customers', label: 'rows deleted'}}));
  must(Number((await main.click()).data?.customers) === 1, 'Dev is deleted');
  await n1.at(5700);
  await main.set(ask(DANA, '{\n  customers(sort: [id_asc]) { data { id name email } }\n}', {rows: {path: 'data.customers.data', title: 'customers'}}));
  must((await main.run()).data?.customers.data.every((c) => c.name !== 'Dev Rao'), 'he is gone from the list');
  await n1.said;
  must(Number((await act('mutation { customers(delete: { id: 1 }) }')).data?.customers) === 1, 'Ada is deleted too');

  await cut(d, () => main.set(sql(PEOPLE)));
  const n2 = beat(d, 'n2');
  await n2.at(700);
  const kept = (await main.run()).rows.find((r) => r.id === '4');
  must(kept?.name === 'Dev Rao' && kept.deleted_at !== 'NULL', 'his row is only marked');
  await n2.at(4600);
  await main.set(sql(TRAIL));
  const all = JSON.stringify((await main.run()).rows);
  must(all.includes('dev.old@example.com') && all.includes('dev@example.com'), `the trail holds both addresses (${all})`);
  await n2.said;

  await stage.act('pass'); // the rule goes into the settings and the host starts with it
  await settings();
  const n3 = beat(d, 'n3');
  await n3.at(7200); await light(1);
  await n3.said;

  await consoleBack({...log, request: 'dotnet BifrostHost.dll'});
  const n4 = beat(d, 'n4');
  await n4.at(600);
  await pass('1 tables swept, 0 rows purged');
  await n4.said;

  await cut(d, () => main.set({...log, title: 'SQL Server', endpoint: 'shop', request: 'UPDATE customers SET deleted_at = DATEADD(day, -31, deleted_at)\nWHERE deleted_at IS NOT NULL', action: 'age'}));
  const n5 = beat(d, 'n5');
  await n5.at(900);
  await main.click();
  await n5.at(4700);
  await main.set({...log, request: 'dotnet BifrostHost.dll'});
  await pass('1 rows purged, 0 tables skipped, 1 rows failed');
  await n5.at(10300);
  await main.set(sql(TRAIL));
  const after = (await main.run()).rows.filter((r) => r.entity_id.includes('4'));
  must(after.length === 1 && after[0].op === 'erase' && after[0].before === 'NULL' && after[0].after === 'NULL', `Dev's trail is one line without values (${JSON.stringify(after)})`);
  await n5.said;
  await d.hold('payoff: the row and its trail are gone', 500);

  await cut(d, () => main.set(sql('SELECT c.name AS customer, o.id AS order_id, o.status AS status\nFROM orders o JOIN customers c ON c.id = o.customer_id\nWHERE c.id = 1')));
  const n6 = beat(d, 'n6');
  await n6.at(1200);
  must((await main.run()).rows.length === 2, 'Ada still has two orders');
  await n6.said;

  await cut(d, () => main.set(ask(PETRA, `mutation {
  l1: order_items(delete: { id: 1 })
  l2: order_items(delete: { id: 2 })
  l5: order_items(delete: { id: 5 })
  o1: orders(delete: { id: 1 })
  o4: orders(delete: { id: 4 })
}`, {compact: true})));
  const n7 = beat(d, 'n7');
  await n7.at(2600);
  const cleared = await main.click();
  must(!cleared.errors && Object.values(cleared.data).every((v) => Number(v) === 1), `Petra removes the orders (${JSON.stringify(cleared)})`);
  await n7.at(6000);
  await main.set({...log, request: 'dotnet BifrostHost.dll'});
  await pass('1 rows purged, 0 tables skipped, 0 rows failed');
  await n7.said;

  await cut(d, () => main.set(sql('SELECT id, customer_id, email FROM sessions ORDER BY id')));
  const n8 = beat(d, 'n8');
  await n8.at(700);
  must((await main.run()).rows[0].email === 'ada@example.com', "sessions still has Ada's address");
  await n8.said;
  const n9 = beat(d, 'n9');
  await n9.said;
  await d.sleep(400);
  d.mark('tagline');
}
