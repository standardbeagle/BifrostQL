// The Shop database behind a host with chat in it, and real chats held with it:
// what the films about the chat module have in common.
//
//   const shop = await shopChat(stage, {port, people, metadata: [...]});
//   const turn = await shop.ask('west', 'Which orders are still open?');   // {conversation, question, events, answer, ms}
//   const next = await shop.ask('west', 'And what is in it?', {conversation: turn.conversation});
//
// A turn is the chat endpoint's own event stream, read to its end; `decide`
// answers a write proposal the way a person would. The turns run while the
// stage comes up and shop-app.mjs shows their events at the voice's pace.
// The model is Claude, through model-proxy.mjs, which has to be running.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {modelAccess, signedIn} from './stage.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const CHAT_HOST = 'site/videos/hosts/ChatHost';
export const CHAT_SQL = path.join(here, 'shop-chat', 'chat-tables.sql');
// A region on every order line, for hosts whose people may only see their own.
export const LINES_SQL = path.join(here, 'shop-chat', 'order-items-region.sql');
export const CHAT_TABLES = [
  'dbo.conversations { chat-conversations: enabled; chat-title: title; tenant-filter: tenant_id }',
  'dbo.messages { chat-messages: enabled; chat-role: role; chat-content: content; chat-conversation-fk: conversation_id; chat-created-at: created_at; tenant-filter: tenant_id }',
];
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)
const PHOTOS = {1: 'tent.png', 2: 'stove.png', 3: 'headlamp.png'};

// SQL that gives products a photo column holding the three drawings.
export const photoSql = () => `ALTER TABLE products ADD photo VARBINARY(MAX) NULL;\nGO\n${Object.entries(PHOTOS)
  .map(([id, f]) => `UPDATE products SET photo = 0x${fs.readFileSync(path.join(here, 'shop-chat', f)).toString('hex')} WHERE id = ${id};`).join('\n')}\n`;

export async function shopChat(stage, {id = 'host', db, port, metadata, people, model = 'anthropic/claude-sonnet-5.6', schema = []}) {
  stage.build({projects: [CHAT_HOST]});
  db ??= stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'demos', 'quickstart', 'db', 'shop.sql'), CHAT_SQL, ...schema]});
  const signed = signedIn({issuer: 'shop-dev', audience: 'shop',
    people: Object.fromEntries(Object.entries(people).map(([who, p]) => [who, {name: p.name, claims: {[TENANT_CLAIM]: p.region}}]))});
  const access = modelAccess(model);
  const host = await stage.startHost(id, {db, port, provider: 'sqlserver', metadata: [...CHAT_TABLES, ...metadata], project: CHAT_HOST,
    settings: {...signed.host.settings, BifrostQL: {...signed.host.settings.BifrostQL, Chat: access.chat}},
    env: {...signed.host.env, ...access.env}, readyHeaders: Object.values(signed.headers)[0]});
  stage.consoleActions({db, graphql: host.graphql, people: signed});
  const post = (who, route, body) => fetch(`${host.url}/_chat/conversations${route}`, {method: 'POST', signal: AbortSignal.timeout(120000),
    headers: {'Content-Type': 'application/json', ...signed.headers[who]}, body: JSON.stringify(body)});

  async function ask(who, question, {conversation, title = question, decide} = {}) {
    const t0 = Date.now();
    if (!conversation) {
      const made = await post(who, '', {title});
      if (!made.ok) throw new Error(`no conversation: HTTP ${made.status} ${await made.text()}`);
      const body = await made.json();
      conversation = body.id ?? body.conversationId;
      if (!conversation) throw new Error(`no conversation id in ${JSON.stringify(body)}`);
    }
    const res = await post(who, `/${conversation}/messages`, {content: question});
    if (!(res.headers.get('content-type') || '').startsWith('text/event-stream')) throw new Error(`no stream: HTTP ${res.status} ${await res.text()}`);
    const events = []; let rest = '';
    for await (const chunk of res.body.pipeThrough(new TextDecoderStream())) {
      const frames = (rest + chunk).split('\n\n');
      rest = frames.pop();
      for (const f of frames) {
        const type = f.match(/^event: (.*)$/m)?.[1], data = f.match(/^data: (.*)$/m)?.[1];
        if (!type) continue; // a heartbeat
        events.push({type, ...JSON.parse(data)});
        if (type === 'confirmation') {
          const answered = await post(who, `/${conversation}/confirmations/${events.at(-1).confirmationId}`, await decide(events.at(-1)));
          if (!answered.ok) throw new Error(`the decision was refused: HTTP ${answered.status} ${await answered.text()}`);
        }
      }
    }
    for (const e of events) if (e.type !== 'delta') console.log(`[chat ${who}] ${JSON.stringify(e).slice(0, 600)}`);
    const answer = events.filter((e) => e.type === 'delta').map((e) => e.text).join('');
    console.log(`[chat ${who}] ${question} -> ${answer}`);
    if (events.at(-1)?.type !== 'done') throw new Error(`the turn did not finish: ${JSON.stringify(events.at(-1))}`);
    // A picture's bytes, as the app would fetch them with the person's sign-in.
    for (const item of events.filter((e) => e.type === 'media').flatMap((e) => e.items)) {
      const m = /^bifrost-media:\/\/([^/]+)\/(.+)$/.exec(item.mediaReference);
      const img = await fetch(`${host.url}/_chat/media/${m[1]}/${m[2]}`, {headers: signed.headers[who]});
      if (!img.ok) throw new Error(`no picture for ${item.mediaReference}: HTTP ${img.status}`);
      item.src = `data:${img.headers.get('content-type')};base64,${Buffer.from(await img.arrayBuffer()).toString('base64')}`;
    }
    return {conversation, question, events, answer, ms: Date.now() - t0};
  }
  return {db, host, people: signed, ask, tools: async () => (await fetch(`${host.url}/tools`, {headers: Object.values(signed.headers)[0]})).json()};
}
