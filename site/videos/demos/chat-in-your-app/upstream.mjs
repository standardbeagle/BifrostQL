// Upstream for chat-in-your-app: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it. Needs stage/model-proxy.mjs running.
//
// Off camera it builds the chat host (hosts/ChatHost), creates the Shop
// database with the two chat tables and a region on every order line, starts the host, and holds two real
// conversations with Claude: Wes's question and follow-up, and the same question from Eve.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {codePage, consolePage, settingsPage, sourcePage} from '../../stage/console-page.mjs';
import {CHAT_HOST, CHAT_SQL, CHAT_TABLES, LINES_SQL, shopChat} from '../../stage/shop-chat.mjs';
import {shopAppPage} from '../../stage/shop-app.mjs';
import {partsPage} from './parts-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5445), host: 5446};
const WES = {name: 'Wes', region: 'west', color: '#e3b341'}, EVE = {name: 'Eve', region: 'east', color: '#39c5cf'};
const TABLES = ['dbo.orders { tenant-filter: region; chat-connector: explore }', 'dbo.order_items { tenant-filter: region; chat-connector: explore }',
  'dbo.products { chat-connector: explore }', 'dbo.customers { chat-connector: explore }'];

await runUpstream('chat-in-your-app', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const shop = await shopChat(stage, {port: PORTS.host, people: {west: WES, east: EVE}, schema: [LINES_SQL], metadata: [...TABLES, 'dbo.customers.email { visibility: hidden }']});
  const ordersOf = async (who) => {
    const {data, errors} = await stage.actions[`graphql-${who}`]({query: '{ orders(sort: [id_asc]) { data { id status customers { name } } } }'});
    if (errors) throw new Error(`the app's orders query failed: ${JSON.stringify(errors)}`);
    return data.orders.data.map((o) => ({order: o.id, customer: o.customers.name, status: o.status}));
  };
  const question = 'Which open orders are worth more than 100 dollars?';
  const first = await shop.ask('west', question, {title: 'Open orders'});
  const next = await shop.ask('west', 'What is in the other open one?', {conversation: first.conversation});
  const eve = await shop.ask('east', question, {title: 'Open orders'});
  Object.assign(stage.state, {first, next, eve, orders: await ordersOf('west'), eveOrders: await ordersOf('east')});

  stage.routes['/app'] = async () => ({body: shopAppPage(WES)});
  stage.routes['/eve'] = async () => ({body: shopAppPage(EVE)});
  stage.routes['/parts'] = async () => ({body: partsPage()});
  stage.routes['/tables'] = async () => ({body: codePage('chat-tables.sql', 'two tables in the shop\'s database',
    fs.readFileSync(CHAT_SQL, 'utf8').trimEnd().split('\n').map((text, i) => ({n: i + 1, text})), {size: 24, mark: ['TABLE conversations', 'TABLE messages']})});
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host',
    {BifrostQL: {Metadata: JSON.parse(fs.readFileSync(shop.host.appsettings, 'utf8')).BifrostQL.Metadata}}, {size: 21, mark: [...CHAT_TABLES, ...TABLES]})});
  const program = fs.readFileSync(path.join(REPO, CHAT_HOST, 'Program.cs'), 'utf8').trimEnd();
  const lineOf = (needle) => program.split('\n').findIndex((l) => l.includes(needle)) + 1;
  const spans = [[lineOf('AddBifrostQL('), lineOf('BindStandardConfig')], [lineOf('app.UseBifrostQL'), lineOf('chat.SystemPrompt')]];
  if (spans.flat().some((n) => !n)) throw new Error('Program.cs no longer has the lines the film shows');
  stage.routes['/program'] = async () => ({body: sourcePage('Program.cs', 'the BifrostQL host', program, spans, {size: 26, mark: ['app.UseBifrostChat(']})});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.serveFrame(PORTS.frame, {main: '/app', title: 'Shop'});
});
