// Upstream for ai-change: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it. Needs stage/model-proxy.mjs running.
//
// Off camera it builds the chat host (hosts/ChatHost), creates the Shop
// database with the two chat tables, and lets Claude propose changes to
// orders. Wes holds one real conversation: approves the first change, declines
// the second. The order's status is read from SQL Server while each proposal
// waits and again after the answer, so the page shows what was stored when.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {shopChat} from '../../stage/shop-chat.mjs';
import {shopAppPage} from '../../stage/shop-app.mjs';
import {choicesPage} from './choices-page.mjs';
import {changed, comparePage} from './compare-page.mjs';
import {metadataLines, rulePage} from './rule-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5475), host: 5476};
const WES = {name: 'Wes', region: 'west', color: '#e3b341'};
const TABLE = 'dbo.orders';
const RULES = ['tenant-filter: region', 'chat-connector: explore,plan', 'chat-plan-operations: update'];
const SQL = 'SELECT id, region, status FROM orders ORDER BY id';

await runUpstream('ai-change', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const shop = await shopChat(stage, {port: PORTS.host, people: {west: WES}, metadata: metadataLines(TABLE, RULES)});
  const page = async () => {
    const {data, errors} = await stage.actions['graphql-west']({query: '{ orders(sort: [id_asc]) { data { id status customers { name } } } }'});
    if (errors) throw new Error(`the app's orders query failed: ${JSON.stringify(errors)}`);
    return data.orders.data.map((o) => ({order: o.id, customer: o.customers.name, status: o.status}));
  };
  const turn = async (question, answer, conversation) => {
    const waiting = [];
    const t = await shop.ask('west', question, {conversation, title: 'Orders', decide: async () => { waiting.push(await page()); return answer; }});
    if (waiting.length !== 1) throw new Error(`one proposal expected for "${question}", got ${waiting.length}`);
    return {...t, waiting: waiting[0], after: await page()};
  };
  const stored = async () => (await stage.actions['sql-rows']({sql: SQL})).rows;
  const before = await page(), first = await stored();
  const items = (await stage.actions['sql-rows']({sql: 'SELECT p.name AS name, i.quantity AS quantity FROM order_items i JOIN products p ON p.id = i.product_id WHERE i.order_id = 1 ORDER BY i.id'})).rows;
  const ship = await turn('Order 4 just went out. Mark it as shipped.', {approve: true});
  const hold = await turn('Order 1 too, please.', {approve: false, reason: "The tent isn't packed yet."}, ship.conversation);
  Object.assign(stage.state, {before, ship, hold, items, changed: changed(first, await stored())});

  stage.routes['/app'] = async () => ({body: shopAppPage(WES)});
  stage.routes['/choices'] = async () => ({body: choicesPage()});
  stage.routes['/settings'] = async () => ({body: rulePage(TABLE, RULES, ['update'])});
  stage.routes['/sql'] = async () => ({body: comparePage(SQL, first, await stored())});
  stage.serveFrame(PORTS.frame, {main: '/app', title: 'Shop'});
});
