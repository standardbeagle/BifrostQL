// Upstream for provider-connect: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds hosts/ConnectHost, creates the connections table in
// PostgreSQL (db/connect.sql), adds Dana and Sam, and starts two local stand-ins
// for QuickBooks and Slack (stand-in.mjs). Passwords, client secrets and the
// encryption key are made for this take; the host gets them only through its
// environment, and no page shows one.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {escapeHtml} from '../../stage/html.mjs';
import {portFree, REPO, runUpstream, selectColumns, signedIn} from '../../stage/stage.mjs';
import {filePage, graphqlPage, sidePage, sqlPage} from './pages.mjs';
import {standIn} from './stand-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5591), host: 5593, quickbooks: 5596, slack: 5597};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/ConnectHost';
const PAGE = '/settings/integrations';
const TABLE = 'public.integration_connections';
const READ_RULE = `${TABLE} { policy-actions: read[integrations.manage]; policy-write-deny: provider,person_id,status,error,connected_at,token_expires_at,external_account_id,external_account_name }`;
const TOKEN_RULE = `${TABLE}.access_token, ${TABLE}.refresh_token { visibility: hidden; encrypt: aes-256-gcm; key-ref: config:connectors }`;
const SECRET = (provider) => `Connectors__Providers__${provider}__OAuth__ClientSecret`;
const PEOPLE = {
  Dana: {id: 1, email: 'dana@example.com', name: 'Dana Reyes', roles: 'admin,integrations.manage'},
  Sam: {id: 2, email: 'sam@example.com', name: 'Sam Cole', roles: 'clerk'},
};
const at = (port) => ({AuthorizeUrl: `http://127.0.0.1:${port}/authorize`, TokenUrl: `http://127.0.0.1:${port}/token`, RevokeUrl: `http://127.0.0.1:${port}/revoke`});
const CONNECTORS = {
  PublicBaseUrl: `http://127.0.0.1:${PORTS.host}`, ConnectionsTable: TABLE, ConnectRequires: 'integrations.manage',
  Providers: {
    quickbooks: {Scope: 'account', OAuth: {...at(PORTS.quickbooks), ClientId: 'shop-bookkeeping', ClientAuth: 'basic',
      Scopes: 'com.intuit.quickbooks.accounting', AccountIdParam: 'realmId'}},
    slack: {Scope: 'account', OAuth: {...at(PORTS.slack), ClientId: 'shop-chat', Scopes: 'commands,chat:write',
      AccountIdField: 'team.id', AccountNameField: 'team.name'}},
  },
};

// The password hash ASP.NET Core's PasswordHasher (V3) reads: PBKDF2-HMAC-SHA512.
const passwordHash = (password, iterations = 210000) => {
  const salt = crypto.randomBytes(16), head = Buffer.alloc(13);
  head[0] = 1; head.writeUInt32BE(2, 1); head.writeUInt32BE(iterations, 5); head.writeUInt32BE(16, 9);
  return Buffer.concat([head, salt, crypto.pbkdf2Sync(password, salt, iterations, 32, 'sha512')]).toString('base64');
};

await runUpstream('provider-connect', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  // "Without writing OAuth code": the host has none, and its page only links to the connect address.
  const wwwroot = path.join(REPO, HOST, 'wwwroot');
  for (const f of [path.join(REPO, HOST, 'Program.cs'), path.join(wwwroot, 'integrations.html')]) {
    if (/oauth|token|client_|redirect_uri|[?&](state|code)=/i.test(fs.readFileSync(f, 'utf8'))) throw new Error(`${path.basename(f)} has OAuth code in it`);
  }

  const secret = () => crypto.randomBytes(24).toString('hex');
  const secrets = {quickbooks: secret(), slack: secret()};
  const passwords = Object.fromEntries(Object.keys(PEOPLE).map((p) => [p, secret()]));
  const people = Object.entries(PEOPLE).map(([who, p]) => `(${p.id}, '${p.email}', '${p.name}', '${passwordHash(passwords[who])}', '${p.roles}')`);
  const db = stage.database('postgres', 'connect', {schema: [path.join(here, 'db', 'connect.sql'),
    `INSERT INTO app_users (id, email, display_name, password_hash, roles) VALUES ${people.join(', ')};`]});

  for (const p of [PORTS.quickbooks, PORTS.slack]) await portFree(p);
  const providers = {
    quickbooks: standIn({name: 'QuickBooks', port: PORTS.quickbooks, clientId: 'shop-bookkeeping', clientSecret: secrets.quickbooks, auth: 'basic',
      callback: {realmId: '9130357766'}, account: ['Company', 'ID 9130357766'], token: (made) => ({refresh_token: made('rt-'), expires_in: 3600})}),
    slack: standIn({name: 'Slack', port: PORTS.slack, clientId: 'shop-chat', clientSecret: secrets.slack,
      account: ['Workspace', 'Trail Shop'], token: () => ({ok: true, team: {id: 'T024SHOP', name: 'Trail Shop'}})}),
  };
  for (const p of Object.values(providers)) await p.start();

  // The host serves its page from its content root. A new root key needs an empty key directory.
  const keys = path.join(WORK, 'keys');
  fs.rmSync(keys, {recursive: true, force: true});
  fs.mkdirSync(keys, {recursive: true});
  fs.cpSync(wwwroot, path.join(WORK, 'host', 'wwwroot'), {recursive: true});
  const probe = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {probe: {roles: ['admin']}}});
  const rootKey = crypto.randomBytes(32).toString('base64');
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'postgres', project: HOST,
    metadata: ['public.app_users { visibility: hidden }', READ_RULE, TOKEN_RULE],
    settings: {...probe.host.settings, Connectors: CONNECTORS},
    env: {...probe.host.env, Encryption__RootKey: rootKey, Encryption__KeyDirectory: keys,
      [SECRET('quickbooks')]: secrets.quickbooks, [SECRET('slack')]: secrets.slack},
    readyHeaders: probe.headers.probe});

  // --- what the take asks for --------------------------------------------------------------------
  const sessions = {};
  stage.actions['sign-in'] = async ({who}) => {
    const r = await fetch(`${host.url}/auth/login`, {method: 'POST', headers: {'Content-Type': 'application/json'},
      body: JSON.stringify({login: PEOPLE[who].email, password: passwords[who]})});
    if (r.status !== 204) throw new Error(`${who} signs in (${r.status})`);
    sessions[who] = r.headers.getSetCookie().map((c) => c.split(';')[0]);
    return {url: host.url, cookies: sessions[who].map((c) => ({name: c.slice(0, c.indexOf('=')), value: c.slice(c.indexOf('=') + 1)}))};
  };
  stage.actions.graphql = async ({who, query}) => (await fetch(host.graphql, {method: 'POST',
    headers: {'Content-Type': 'application/json', Cookie: sessions[who].join('; ')}, body: JSON.stringify({query})})).json();
  stage.actions.sql = ({sql}) => ({columns: selectColumns(sql).map((c) => c.replace(/\(.*\)$/, '')),
    rows: db.sql(sql).split('\n').filter((l) => l.trim()).map((l) => l.split('\t'))});
  // One provider's row, its sealed tokens cut after 12 characters.
  stage.actions.row = ({provider}) => {
    const rows = db.sql(`SELECT id, status, external_account_id, external_account_name, left(access_token, 12), left(refresh_token, 12)
      FROM integration_connections WHERE provider = '${provider}';`).split('\n').filter((l) => l.trim()).map((l) => l.split('\t').map((v) => v || null));
    if (rows.length !== 1) throw new Error(`${provider} has one row (${rows.length})`);
    const [id, status, account, name, access_token, refresh_token] = rows[0];
    return {id, status, account, name, access_token, refresh_token};
  };
  stage.actions.provider = ({name}) => ({seen: providers[name].seen});
  // Every secret of this take, looked for where nobody may find it.
  stage.actions.leaks = () => {
    const made = [...Object.values(secrets), ...Object.values(passwords), rootKey, ...Object.values(providers).flatMap((p) => p.issued)];
    const places = {log: fs.readFileSync(path.join(WORK, 'host.log'), 'utf8'), settings: fs.readFileSync(host.appsettings, 'utf8'),
      table: db.sql('SELECT * FROM integration_connections;')};
    return {made: made.length, in: Object.keys(places).filter((p) => made.some((s) => places[p].includes(s)))};
  };

  // --- pages ---------------------------------------------------------------------------------------
  const settings = () => JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
  // A section as the file has it, without the braces around it.
  const section = (o) => JSON.stringify(o, null, 2).split('\n').slice(1, -1).map((l) => l.slice(2));
  // A name from the host process's own environment; its value never leaves this function.
  const environment = (...names) => {
    const vars = new Map(fs.readFileSync(`/proc/${stage.procs.get('host').child.pid}/environ`, 'utf8').split('\0').map((v) => [v.slice(0, v.indexOf('=')), v.slice(v.indexOf('=') + 1)]));
    for (const n of names) if (!vars.get(n)) throw new Error(`the host's environment has no ${n}`);
    if (vars.get(SECRET('quickbooks')) === vars.get(SECRET('slack'))) throw new Error('the two providers share a secret');
    return names.map((n) => `${n}=••••••••`);
  };
  stage.routes['/config/quickbooks'] = async () => ({body: filePage('appsettings.json', 'Connectors → Providers', section({quickbooks: settings().Connectors.Providers.quickbooks}),
    ['Url"', '"ClientId"', '"Scopes"'], {size: 27, strip: `127.0.0.1:${PORTS.quickbooks} is a local stand-in for QuickBooks`})});
  stage.routes['/environment'] = async () => ({body: filePage("the host's environment", 'values hidden here', environment(SECRET('quickbooks'), 'Encryption__RootKey', 'Encryption__KeyDirectory'),
    ['ClientSecret'], {size: 29, strip: 'Encryption__RootKey and Encryption__KeyDirectory are set here too'})});
  stage.routes['/config/permission'] = async () => {
    const {Providers, ...rest} = settings().Connectors;
    const lines = section({Connectors: {...rest, Providers: {}}});
    return {body: filePage('appsettings.json', 'the BifrostQL host', lines.map((l) => l.replace('"Providers": {}', `"Providers": { ${Object.keys(Providers).map((p) => `"${p}": …`).join(', ')} }`)),
      ['"ConnectRequires"'], {size: 31})};
  };
  stage.routes['/config/slack'] = async () => ({body: filePage('appsettings.json', 'Connectors → Providers', section({slack: settings().Connectors.Providers.slack}),
    ['"AccountNameField"'], {size: 27, strip: `its own secret: <code>${escapeHtml(environment(SECRET('slack'))[0])}</code>`})});
  stage.routes['/config/tokens'] = async () => {
    const rule = JSON.stringify(settings().BifrostQL.Metadata.find((m) => m === TOKEN_RULE));
    const lines = [`"${TABLE}.access_token,`, ` ${TABLE}.refresh_token {`, '   visibility: hidden;', '   encrypt: aes-256-gcm;', '   key-ref: config:connectors }"'];
    if (lines.map((l) => l.trim()).join(' ') !== rule) throw new Error("the page doesn't show the metadata line as the file has it");
    return {body: filePage('appsettings.json', 'BifrostQL → Metadata', lines, ['_token', 'visibility', 'encrypt', 'key-ref'], {size: 36, strip: 'one line of the file, wrapped here', notes: {3: 'name of the key, not the key'}})};
  };
  stage.routes['/sql'] = async () => ({body: sqlPage('PostgreSQL')});
  stage.routes['/graphql'] = async () => ({body: graphqlPage()});
  stage.routes['/side'] = async () => ({body: sidePage()});

  Object.assign(stage.state, {app: `${host.url}${PAGE}`, servers: {[host.url]: 'BifrostQL',
    [`http://127.0.0.1:${PORTS.quickbooks}`]: 'local stand-in for QuickBooks', [`http://127.0.0.1:${PORTS.slack}`]: 'local stand-in for Slack'},
  rule: `${READ_RULE.slice(0, READ_RULE.indexOf(';') + 1)} … }`});
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Trail Shop'});
});
