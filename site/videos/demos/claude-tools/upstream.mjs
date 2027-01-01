// Upstream for claude-tools: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it. Needs stage/model-proxy.mjs running.
//
// Off camera it builds the chat host (hosts/ChatHost), creates the Shop
// database with the two chat tables and a picture per product, and starts the
// host twice: with the shop's rules alone, and with a connector on orders and
// on products. Wes holds real chats with Claude through both.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {codePage, consolePage} from '../../stage/console-page.mjs';
import {photoSql, shopChat} from '../../stage/shop-chat.mjs';
import {shopAppPage} from '../../stage/shop-app.mjs';
import {metadataLine, toolsPage} from './tools-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5447), bare: 5448, tools: 5449};
const WES = {name: 'Wes', region: 'west', color: '#e3b341'};
const RULE = 'dbo.orders { tenant-filter: region }';
// One source for the host's settings and the page that shows them.
const TABLES = [
  {table: 'dbo.orders', has: ['tenant-filter: region'], adds: ['chat-connector: explore'], tools: [{name: 'explore_orders', says: 'look rows up'}, {name: 'aggregate_orders', says: 'count rows and add up'}]},
  {table: 'dbo.products', has: [], adds: ['chat-connector: media', 'chat-media-column: photo', 'chat-media-caption: name'], tools: [{name: 'media_products', says: 'show a picture'}]},
];
const OPEN = 'How many orders are still open?';

await runUpstream('claude-tools', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const people = {west: WES}, photos = path.join(stage.workDir, 'photos.sql');
  fs.writeFileSync(photos, photoSql());
  const bare = await shopChat(stage, {id: 'bare', port: PORTS.bare, people, metadata: [RULE], schema: [photos]});
  const shop = await shopChat(stage, {id: 'host', db: bare.db, port: PORTS.tools, people, metadata: TABLES.map(metadataLine)});
  const {data, errors} = await stage.actions['graphql-west']({query: '{ products(sort: [id_asc]) { data { name price } } }'});
  if (errors) throw new Error(`the app's products query failed: ${JSON.stringify(errors)}`);
  const [none, tools] = [await bare.tools(), await shop.tools()];
  const [without, open, photo, email] = await Promise.all([bare.ask('west', OPEN), shop.ask('west', OPEN),
    shop.ask('west', 'Show me the trail tent.'), shop.ask('west', "What's Ada Park's email address?")]);
  Object.assign(stage.state, {without, open, photo, email, noTools: none.length, tools: tools.map((t) => t.name),
    products: data.products.data.map((p) => ({product: p.name, price: Number(p.price).toFixed(2)})),
    inDatabase: bare.db.sql("SET NOCOUNT ON;\nSELECT CONCAT('open=', region, ':', COUNT(*)) FROM orders WHERE status = 'open' GROUP BY region;\nGO\n").match(/open=\w+:\d+/g)});

  // What the explore line brings besides the two the film names: the tools that draw on the dashboard.
  const named = TABLES.flatMap((t) => t.tools.map((x) => x.name)), views = tools.map((t) => t.name).filter((n) => !named.includes(n));
  if (!views.includes('show_grid') || !views.includes('show_chart') || !views.some((n) => /dashboard/.test(n))) throw new Error(`the other tools are not the view tools: ${views}`);
  const counting = tools.find((t) => t.name === 'aggregate_orders');
  if (!counting) throw new Error(`no aggregate_orders among ${tools.map((t) => t.name)}`);
  const definition = JSON.stringify({name: counting.name, description: counting.description, input_schema: counting.schema}, null, 2).split('\n');
  stage.state.definitionLines = definition.length;
  stage.routes['/app'] = async () => ({body: shopAppPage(WES)});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/definition'] = async () => ({body: codePage('aggregate_orders', 'one tool, as Claude gets it', definition.map((text, i) => ({n: i + 1, text})), {size: 20})});
  stage.routes['/tools'] = async () => ({body: toolsPage(TABLES.map((t, i) => i ? t : {...t, also: `and ${views.length} tools for grids, charts and a dashboard`}))});
  stage.serveFrame(PORTS.frame, {main: '/app', title: 'Shop'});
});
