// Upstream for ask-the-database: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the MCP host (hosts/McpHost), creates the Shop database
// from the quickstart film's shop.sql, starts the host with no rules, and runs
// three real Claude Code sessions: the question with nothing connected, the
// same question with the MCP server, and a request to change an order.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {consolePage, settingsPage, sourcePage} from '../../stage/console-page.mjs';
import {schemaPage, sqlServerSchema} from '../../stage/schema-page.mjs';
import {assistantSession, sessionPage} from '../../stage/assistant.mjs';
import {MCP_HOST, logged, shopAssistant} from '../../stage/shop-assistant.mjs';
import {waysPage} from './ways-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5443), host: 5444};
const QUESTION = 'Which orders are still open, and what is in each one?';

await runUpstream('ask-the-database', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const shop = await shopAssistant(stage, {port: PORTS.host, metadata: [], people: {clerk: {name: 'Sam', region: 'west'}}});
  const [alone, open, change] = await Promise.all([
    assistantSession({cwd: path.join(stage.workDir, 'assistant', 'alone'), server: 'none', prompt: QUESTION}),
    shop.ask('clerk', QUESTION),
    shop.ask('clerk', 'Mark order 1 as shipped.'),
  ]);
  logged('alone', alone);
  stage.state.sessions = {alone, open, change};
  for (const s of Object.values(stage.state.sessions)) delete s.events;

  const pane = (sub) => ({title: 'Claude Code', sub, color: '#d2a8ff'});
  stage.routes['/schema'] = async () => ({body: schemaPage(sqlServerSchema(shop.db), {title: 'Shop', kicker: 'the database behind the store',
    order: ['customers', 'orders', 'products', 'order_items'], columns: 2, zoom: 1.6})});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/ways'] = async () => ({body: waysPage()});
  stage.routes['/alone'] = async () => ({body: sessionPage(pane('no database connected'))});
  stage.routes['/session'] = async () => ({body: sessionPage(pane('connected: shop'))});
  const program = fs.readFileSync(path.join(REPO, MCP_HOST, 'Program.cs'), 'utf8').trimEnd();
  const lineOf = (needle) => program.split('\n').findIndex((l) => l.includes(needle)) + 1;
  const spans = [[lineOf('AddBifrostQL('), lineOf('AddBifrostQL(')], [lineOf('AddBifrostMcpHttp('), lineOf('EnableWrites')], [lineOf('MapBifrostMcp('), lineOf('MapBifrostMcp(') + 3]];
  if (spans.flat().some((n) => !n)) throw new Error('Program.cs no longer has the lines the film shows');
  stage.routes['/program'] = async () => ({body: sourcePage('Program.cs', 'the BifrostQL host', program, spans,
    {size: 23, mark: ['AddBifrostMcpHttp(', 'MapBifrostMcp(', 'EnableWrites']})});
  // The client's own file, as assistant.mjs wrote it for the session: the token is a variable's name.
  stage.routes['/client'] = async () => ({body: settingsPage('.mcp.json', 'the assistant', JSON.parse(fs.readFileSync(path.join(stage.workDir, 'assistant', 'clerk', 'mcp.json'), 'utf8')),
    {size: 28, mark: [shop.url]})});
  stage.serveFrame(PORTS.frame, {main: '/schema', title: 'Shop'});
});
