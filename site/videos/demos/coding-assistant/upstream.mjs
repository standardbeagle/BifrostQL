// Upstream for coding-assistant: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the MCP host (hosts/McpHost), creates the Shop database
// from the quickstart film's shop.sql, and asks Claude Code for the same query
// twice: with nothing connected, then with the shop's MCP server. The take runs
// both queries in SQL Server, as the assistant wrote them.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {consolePage, settingsPage, sourcePage} from '../../stage/console-page.mjs';
import {assistantSession, sessionPage} from '../../stage/assistant.mjs';
import {MCP_HOST, logged, shopAssistant} from '../../stage/shop-assistant.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5450), host: 5451};
const REQUEST = 'I need a report for our shop database: how much money each product has brought in, highest first. Just the SQL Server query, please.';
const queryIn = (session) => {
  const sql = /```sql\s*\n([^]*?)```/i.exec(session.steps.at(-1).text)?.[1]?.trim();
  if (!sql) throw new Error(`the assistant gave no query: ${session.steps.at(-1).text.slice(0, 400)}`);
  return sql.replace(/;\s*$/, '');
};

await runUpstream('coding-assistant', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const shop = await shopAssistant(stage, {port: PORTS.host, metadata: [], people: {dev: {name: 'Sam', region: 'west'}}});
  // One query as somebody pastes it into SQL Server: a table, or the server's own message.
  stage.actions['sql-pasted'] = async ({sql}) => {
    const lines = (text) => shop.db.sql(`SET NOCOUNT ON;\n${text}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim());
    try {
      const columns = lines(`SELECT name FROM sys.dm_exec_describe_first_result_set(N'${sql.replace(/'/g, "''")}', NULL, 0)`);
      return {columns, rows: lines(sql).map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])))};
    } catch (e) {
      const said = e.message.match(/Msg \d+[^\n]*\n[^\n]+/)?.[0];
      if (!said) throw e;
      return {text: said.replace(/, Server [^,\n]*/, '')};
    }
  };
  const [alone, connected] = await Promise.all([
    assistantSession({cwd: path.join(stage.workDir, 'assistant', 'alone'), server: 'none', prompt: REQUEST}),
    shop.ask('dev', REQUEST),
  ]);
  logged('alone', alone);
  stage.state.sessions = {alone, connected};
  stage.state.queries = {alone: queryIn(alone), connected: queryIn(connected)};
  for (const s of Object.values(stage.state.sessions)) delete s.events;
  for (const [k, sql] of Object.entries(stage.state.queries)) console.log(`[query ${k}] ${JSON.stringify(await stage.actions['sql-pasted']({sql}))}`);

  const pane = (sub) => ({title: 'Claude Code', sub, color: '#d2a8ff'});
  stage.routes['/alone'] = async () => ({body: sessionPage(pane('no database connected'))});
  stage.routes['/session'] = async () => ({body: sessionPage(pane('connected: shop'))});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/client'] = async () => ({body: settingsPage('.mcp.json', 'in the project folder', JSON.parse(fs.readFileSync(path.join(stage.workDir, 'assistant', 'dev', 'mcp.json'), 'utf8')),
    {size: 28, mark: [shop.url, 'Bearer ${SHOP_TOKEN}']})});
  const program = fs.readFileSync(path.join(REPO, MCP_HOST, 'Program.cs'), 'utf8').trimEnd();
  const lineOf = (needle) => program.split('\n').findIndex((l) => l.includes(needle)) + 1;
  const span = [lineOf('AddBifrostMcpHttp('), lineOf('EnableWrites') + 1];
  if (span[0] < 1 || span[1] < 2) throw new Error('Program.cs no longer has the lines the film shows');
  stage.routes['/program'] = async () => ({body: sourcePage('Program.cs', 'the BifrostQL host', program, [span], {size: 25, mark: ['EnableWrites']})});
  stage.serveFrame(PORTS.frame, {main: '/alone', title: 'Shop'});
});
