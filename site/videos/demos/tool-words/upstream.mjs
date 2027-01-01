// Upstream for tool-words: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// Off camera it builds the MCP host (hosts/McpHost), creates the Shop database
// from the quickstart film's shop.sql, and starts the host twice: with the
// general tools alone, and with a tool file beside them. Claude Code gets the
// same question at both. A third start, with one column misspelled in the
// file, has to fail: what it logs is what the film shows.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {codePage} from '../../stage/console-page.mjs';
import {sessionPage} from '../../stage/assistant.mjs';
import {REGION_RULE, shopAssistant} from '../../stage/shop-assistant.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5477), general: 5478, own: 5479, broken: 5456};
const QUESTION = 'Customer 1 is on the phone. Which orders are they still waiting for?';
const FILE = path.join(here, 'shop-tools.json');

await runUpstream('tool-words', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const base = {metadata: [REGION_RULE], people: {west: {name: 'Wes', region: 'west'}}};
  const general = await shopAssistant(stage, {...base, id: 'general', port: PORTS.general});
  const own = await shopAssistant(stage, {...base, db: general.db, id: 'own', port: PORTS.own, settings: {Mcp: {Tools: FILE}}});

  const typo = path.join(stage.workDir, 'shop-tools.json');
  fs.writeFileSync(typo, fs.readFileSync(FILE, 'utf8').replace('"status"]', '"staus"]'));
  let refusal;
  try { await shopAssistant(stage, {...base, db: general.db, id: 'broken', port: PORTS.broken, settings: {Mcp: {Tools: typo}}}); } catch (e) { refusal = e.message; }
  const said = refusal?.includes('exited') && refusal.match(/Declarative MCP tool document validation failed:\s*\n\s*- [^\n]*/)?.[0];
  if (!said) throw new Error(`the host with the misspelled column must stop at startup and say why: ${refusal ?? 'it started'}`);

  const [before, after] = await Promise.all([general.ask('west', QUESTION), own.ask('west', QUESTION)]);
  stage.state.sessions = {before, after};
  for (const s of Object.values(stage.state.sessions)) delete s.events;
  stage.state.refusal = said;

  const file = (text, mark, footer) => codePage('shop-tools.json', 'next to the BifrostQL host', text.trimEnd().split('\n').map((t, i) => ({n: i + 1, text: t})), {size: 17, mark, footer});
  const good = fs.readFileSync(FILE, 'utf8');
  stage.routes['/before'] = async () => ({body: sessionPage({title: 'Claude Code', sub: 'the general tools', color: '#8b949e', count: true})});
  stage.routes['/after'] = async () => ({body: sessionPage({title: 'Claude Code', sub: "the shop's own tool", color: '#3fb950', count: true})});
  stage.routes['/file'] = async () => ({body: file(good, ['"name":', '"description": "What', '"customerId":', '"root":', '"relation":', '"filter":', '"fields": ["id", "status"]'])});
  stage.routes['/typo'] = async () => ({body: file(fs.readFileSync(typo, 'utf8'), ['"staus"'])});
  stage.routes['/refusal'] = async () => ({body: codePage('the BifrostQL host', 'its log, at startup', said.split('\n').flatMap((l) => l.trim().match(/.{1,78}(\s|$)/g)).map((text, i) => ({n: i + 1, text: text.trim()})), {size: 23, mark: ["- Tool '", "'staus'"]})});
  stage.serveFrame(PORTS.frame, {main: '/before', title: 'Shop'});
});
