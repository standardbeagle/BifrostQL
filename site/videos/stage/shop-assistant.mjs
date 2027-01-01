// The Shop database behind the MCP host, and the people whose coding assistant
// asks it questions: what the films about the MCP server have in common.
//
//   const shop = await shopAssistant(stage, {port, metadata, people: {west: {name: 'Wes', region: 'west'}}});
//   const s = await shop.ask('west', 'Which orders are still open?');   // a real session, see assistant.mjs
//
// The sessions run while the stage comes up, all at once, and the take shows
// their steps at the voice's pace. What each did is in the take's log.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {signedIn} from './stage.mjs';
import {assistantSession} from './assistant.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const MCP_HOST = 'site/videos/hosts/McpHost';
export const REGION_RULE = 'dbo.orders { tenant-filter: region }';
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)

export async function shopAssistant(stage, {id = 'host', db, port, metadata, people, settings = {}}) {
  stage.build({projects: [MCP_HOST]});
  db ??= stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'demos', 'quickstart', 'db', 'shop.sql')]});
  const signed = signedIn({issuer: 'shop-dev', audience: 'shop-mcp',
    people: Object.fromEntries(Object.entries(people).map(([id, p]) => [id, {name: p.name, claims: {[TENANT_CLAIM]: p.region}}]))});
  const host = await stage.startHost(id, {db, port, provider: 'sqlserver', metadata, project: MCP_HOST,
    settings: {...signed.host.settings, ...settings}, env: signed.host.env, readyHeaders: Object.values(signed.headers)[0]});
  stage.consoleActions({db, graphql: host.graphql, people: signed});
  const url = `http://127.0.0.1:${port}/mcp`;
  return {
    db, host, url, people: signed,
    ask: async (who, prompt) => logged(who, await assistantSession({cwd: path.join(stage.workDir, 'assistant', id === 'host' ? who : `${id}-${who}`), server: 'shop', url, headers: signed.headers[who], prompt})),
  };
}

// What a session did, in the take's log: a model takes its own way each time.
export const logged = (who, session) => {
  for (const s of session.steps) console.log(`[session ${who}] ${s.t} ${s.tool || ''} ${JSON.stringify(s.text ?? s.args ?? s.data).slice(0, 700)}`);
  return session;
};
