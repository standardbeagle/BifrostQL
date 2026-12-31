// deleted-not-gone: one continuous take on the stage's frame page.
//
// Dana deletes the headlamp by mistake. The API stops showing it, SQL Server
// still has the row with a name and a time, and undo brings it back. Requests
// go to a real host with Dana's token. The take stops when an answer is not
// what the voice says.
import {beat, consoleIn, cut, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const DANA = {name: 'Dana', role: 'manager', color: '#39c5cf'};
const LIST = '{\n  products(sort: [id_asc]) { data { id name price } }\n}';
const show = {rows: {path: 'data.products.data', title: 'products'}};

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
  const names = (a) => a.data?.products.data.map((p) => p.name).join();

  await main.ready();
  await d.stage();
  await d.hideCursor();
  await main.set(sql('SELECT id, name, price FROM products ORDER BY id'));
  await cf().evaluate(() => window.consoleReveal());
  const n1 = beat(d, 'n1');
  await n1.at(1000);
  must((await main.run()).rows.length === 3, 'three products');
  await d.frame([table()], {pad: 60, ms: 1100, max: 1.5});
  await n1.said;

  await settings();
  const n2 = beat(d, 'n2');
  await n2.at(5000); await light(1);
  await n2.said;

  await consoleBack(ask(DANA, 'mutation {\n  products(delete: { id: 3, version: 1 })\n}', {hero: {path: 'data.products', label: 'rows deleted'}}));
  const n3 = beat(d, 'n3');
  await n3.at(1200);
  const gone = await main.click();
  must(Number(gone.data?.products) === 1, `the delete answers 1 (${JSON.stringify(gone)})`);
  await n3.said;

  await cut(d, () => main.set(ask(DANA, LIST, show)));
  const n4 = beat(d, 'n4');
  await n4.at(500);
  must(names(await main.run()) === 'Trail tent,Camp stove', 'the list has two products');
  await n4.at(5000);
  await main.set(ask(DANA, '{\n  products(filter: { id: { _eq: 3 } }) { data { id name price } }\n}', show));
  must(names(await main.run()) === '', 'number 3 gives nothing');
  await n4.said;

  await cut(d, () => main.set(sql('SELECT id, name, deleted_at, deleted_by FROM products ORDER BY id')));
  const n5 = beat(d, 'n5');
  await n5.at(900);
  const kept = (await main.run()).rows[2];
  must(kept.name === 'Headlamp' && kept.deleted_by === 'dana' && kept.deleted_at !== 'NULL', `the row is still there, marked (${JSON.stringify(kept)})`);
  await n5.said;
  await d.hold('payoff: the row never left', 500);

  await cut(d, () => main.set(ask(DANA, '{\n  products(_onlyDeleted: true) { data { id name deleted_at deleted_by } }\n}', show)));
  const n6 = beat(d, 'n6');
  await n6.at(2500);
  must(names(await main.click()) === 'Headlamp', 'the recycle bin holds the headlamp');
  await n6.said;

  await cut(d, () => main.set(ask(DANA, '{\n  change_sets { data { id state requester undo_window_expires_at } }\n}', {rows: {path: 'data.change_sets.data', title: 'change sets'}})));
  const n7 = beat(d, 'n7');
  await n7.at(800);
  const sets = (await main.run()).data?.change_sets.data;
  must(sets?.length === 1 && String(sets[0].id) === '1' && sets[0].requester === 'dana', `one change set, Dana's (${JSON.stringify(sets)})`);
  await n7.said;
  await cut(d, () => main.set(ask(DANA, 'mutation {\n  undo(changeSetId: 1) { undoneRows conflictRows }\n}', {hero: {path: 'data.undo.undoneRows', label: 'rows undone'}})));
  const n8 = beat(d, 'n8');
  await n8.at(700);
  const undone = await main.click();
  must(Number(undone.data?.undo.undoneRows) === 1, `one row undone (${JSON.stringify(undone)})`);
  await n8.at(4200);
  await main.set(ask(DANA, LIST, show));
  must(names(await main.run()) === 'Trail tent,Camp stove,Headlamp', 'the headlamp is back');
  await n8.said;
  await d.hold('payoff: back in the list', 500);
  const n9 = beat(d, 'n9');
  await n9.said;
  await d.sleep(400);
  d.mark('tagline');
}
