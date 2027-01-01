// delete-history-too: one continuous take on the stage's frame page.
//
// The Winter tent, a draft that never launched, and the Camp stove are deleted
// through the API. The tent's row and its planned prices stay in SQL Server
// until the `retain` rule's purge pass takes them. The Camp stove can't go while order lines point at it.
// The film moves the delete dates back in SQL and says so. Pass lines are the
// host's own log. The take stops when an answer is not what the voice says.
import {beat, consoleIn, cut, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const DANA = {name: 'Dana', role: 'manager', color: '#39c5cf'};
const TRAIL = `SELECT op, JSON_VALUE(before, '$.price') AS price_before,\n  JSON_VALUE(after, '$.price') AS price_after\nFROM dbo.__history WHERE entity_id = '{"id":4}' ORDER BY id`;

// Before the recording starts: the draft and its change of price, made through
// the API, and the first answer, which the film opens on.
export const setup = async (d) => {
  const act = (query) => stageClient(d).act('graphql-dana', {query});
  must(Number((await act('mutation { products(insert: { name: "Winter tent", price: 310 }) }')).data?.products) === 4, 'the draft is product 4');
  must(Number((await act('mutation { products(update: { id: 4, price: 289 }) }')).data?.products) === 4, 'with a new price');
  return consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request: 'SELECT id, name, price FROM products ORDER BY id'}, {width: 1000});
};

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const cf = () => d.cf();
  const main = consoleIn(d, cf);
  const ask = (request, more = {}) => ({title: 'GraphQL', endpoint: 'POST /graphql', caller: DANA, action: 'graphql-dana', request, ...more});
  const sql = (request, more = {}) => ({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request, ...more});
  const settings = () => cut(d, () => showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark]'), {cover: false}));
  const consoleBack = (c) => cut(d, async () => { await showMain(d, page, () => typeof window.consoleSet === 'function', {cover: false}); await main.set(c); });
  const light = (i) => cf().evaluate((k) => window.mark(k), i);
  const pass = async (want) => {
    const a = await main.click();
    must(a.text?.includes(want), `the pass logs "${want}" (${JSON.stringify(a)})`);
  };
  const log = {title: 'Terminal', endpoint: 'the host, restarted', action: 'pass', text: true};

  must(d.prep.rows.length === 4 && d.prep.rows[3].name === 'Winter tent', 'four products, the draft among them');
  await main.open();
  const n1 = beat(d, 'n1');
  await n1.said;

  await main.set(ask('mutation {\n  tent: products(delete: { id: 4 })\n  stove: products(delete: { id: 2 })\n}'));
  const n2 = beat(d, 'n2');
  await n2.at(4800); // "She deletes both"
  const gone = (await main.click()).data;
  must(Number(gone?.tent) === 1 && Number(gone?.stove) === 1, 'the draft and the Camp stove are deleted');
  await n2.at(8900); // "Only the Trail tent ..."
  await main.set(ask('{\n  products(sort: [id_asc]) { data { id name price } }\n}', {rows: {path: 'data.products.data', title: 'products'}}));
  must((await main.run()).data?.products.data.map((p) => p.name).join() === 'Trail tent,Headlamp', 'both are gone from the list');
  await n2.said;

  await cut(d, () => main.set(sql('SELECT id, name, price, deleted_at FROM products WHERE id = 4')));
  const n3 = beat(d, 'n3');
  await n3.at(700);
  const kept = (await main.run()).rows[0];
  must(kept?.name === 'Winter tent' && kept.deleted_at !== 'NULL', 'its row is only marked');
  await n3.at(4600);
  await main.set(sql(TRAIL));
  const all = JSON.stringify((await main.run()).rows);
  must(all.includes('310') && all.includes('289'), `the history holds both prices (${all})`);
  await n3.said;

  await stage.act('pass'); // the rule goes into the settings and the host starts with it
  await settings();
  const n4 = beat(d, 'n4');
  await n4.at(5000); await light(1);
  await n4.said;

  await consoleBack({...log, request: 'dotnet BifrostHost.dll'});
  const n5 = beat(d, 'n5');
  await n5.at(600);
  await pass('1 tables swept, 0 rows purged');
  await n5.said;

  await cut(d, () => main.set({...log, title: 'SQL Server', endpoint: 'shop', request: 'UPDATE products SET deleted_at = DATEADD(day, -31, deleted_at)\nWHERE deleted_at IS NOT NULL', action: 'age'}));
  const n6 = beat(d, 'n6');
  await n6.at(900);
  await main.click();
  await n6.at(4700);
  await main.set({...log, request: 'dotnet BifrostHost.dll'});
  await pass('1 rows purged, 0 tables skipped, 1 rows failed');
  await n6.at(9500);
  await main.set(sql("SELECT entity_id, op, changed_at, before, after FROM dbo.__history WHERE entity_id = '{\"id\":4}'"));
  const after = (await main.run()).rows;
  must(after.length === 1 && after[0].op === 'erase' && after[0].before === 'NULL' && after[0].after === 'NULL', `one line without values is left (${JSON.stringify(after)})`);
  await n6.said;
  await d.hold('payoff: the row and its history are gone', 500);

  await cut(d, () => main.set(sql('SELECT p.name AS product, i.order_id, i.quantity\nFROM order_items i JOIN products p ON p.id = i.product_id\nWHERE p.id = 2')));
  const n7 = beat(d, 'n7');
  await n7.at(1200);
  must((await main.run()).rows.length === 3, 'three order lines point at the Camp stove');
  await n7.said;

  await cut(d, () => main.set(sql('SELECT id, written_on, note FROM price_notes ORDER BY id')));
  const n8 = beat(d, 'n8');
  await n8.at(700);
  must((await main.run()).rows[0].note.includes('310'), 'the note still has both prices');
  await n8.said;
  await d.sleep(400);
  d.mark('tagline');
}
