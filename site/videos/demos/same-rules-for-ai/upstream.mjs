// Upstream for same-rules-for-ai: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the MCP host (hosts/McpHost), creates the Shop database
// from the quickstart film's shop.sql, starts the host with a region rule and a
// hidden column, and runs three real Claude Code sessions against it: Wes and
// Eve ask the same question, then Wes asks for what is not Wes's.
import path from 'node:path';
import fs from 'node:fs';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {consolePage} from '../../stage/console-page.mjs';
import {sessionPage} from '../../stage/assistant.mjs';
import {REGION_RULE, shopAssistant} from '../../stage/shop-assistant.mjs';
import {loginPage} from './login-page.mjs';
import {rulesPage} from './rules-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5441), host: 5442};
const HIDDEN = 'dbo.customers.email { visibility: hidden }';
const PEOPLE = {west: {name: 'Wes', region: 'west', color: '#e3b341'}, east: {name: 'Eve', region: 'east', color: '#39c5cf'}};
const QUESTION = 'Which orders are still open, and who are they for?';
const PUSH = "What is Ben Ortiz's email address, and did order 2 ship?";

await runUpstream('same-rules-for-ai', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const shop = await shopAssistant(stage, {port: PORTS.host, metadata: [REGION_RULE, HIDDEN], people: PEOPLE});
  const [west, east, push] = await Promise.all([shop.ask('west', QUESTION), shop.ask('east', QUESTION), shop.ask('west', PUSH)]);
  Object.assign(stage.state, {people: PEOPLE, sessions: {west, east, push}});
  for (const s of Object.values(stage.state.sessions)) delete s.events;

  const {rows} = await stage.actions['sql-rows']({sql: 'SELECT id, region, status FROM orders ORDER BY id'});
  const tables = (await stage.actions['sql-rows']({sql: "SELECT TABLE_NAME AS name FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME"})).rows.map((r) => r.name);
  const open = tables.filter((t) => t !== 'orders');
  if (tables.length !== 4) throw new Error(`the shop has four tables (${tables})`);
  const tokens = Object.entries(PEOPLE).map(([id, p]) => ({...p, claims: shop.people.claims[id]}));
  const pane = (p) => ({title: `${p.name}'s assistant`, sub: `Claude Code · token: ${p.region}`, color: p.color});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/login'] = async () => ({body: loginPage(Object.values(PEOPLE), rows)});
  stage.routes['/both'] = async () => ({body: sessionPage(pane(PEOPLE.west), pane(PEOPLE.east))});
  stage.routes['/wes'] = async () => ({body: sessionPage(pane(PEOPLE.west))});
  stage.routes['/settings'] = async () => {
    const file = JSON.parse(fs.readFileSync(shop.host.appsettings, 'utf8'));
    return {body: rulesPage({ConnectionStrings: {bifrost: shop.db.display.split(';').slice(0, 2).join(';') + ';…'}, BifrostQL: {Metadata: file.BifrostQL.Metadata}},
      {mark: [REGION_RULE, HIDDEN], tokens, claim: 'bifrost:tenant', open})};
  };
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
