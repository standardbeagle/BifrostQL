// Upstream for encrypted-lookup: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// The quickstart's shop, its three addresses in plain text, and a host whose
// one rule encrypts customers.email and keeps a lookup column beside it. A
// second shop with its own host is the first try: the same rule without the
// lookup column. The root key is random per take and reaches the host only through its
// environment; the wrapped data keys go to the take's work directory. Dana
// answers customer mail (role support), Sam packs orders (role warehouse).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const WORK = path.join(here, 'out', '.work', 'stage');
const PORTS = {frame: Number(process.env.PORT || 5531), host: 5533, alone: 5534};
const RULE = 'dbo.customers.email { encrypt: aes-256-gcm; key-ref: config:pii; mask: email; unmask-role: support; blind-index: email_bidx }';
const ALONE = RULE.replace(' blind-index: email_bidx', ''); // encryption without the lookup column

await runUpstream('encrypted-lookup', WORK, async (stage) => {
  stage.build({projects: [HOST_PROJECT]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'lookup.sql')]});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['support']},
    sam: {name: 'Sam', roles: ['warehouse']},
  }});
  const encryptingHost = (id, {db, port, rule}) => {
    const keys = path.join(WORK, `keys-${id}`); // a new root key every take: the old take's data keys go
    fs.rmSync(keys, {recursive: true, force: true});
    fs.mkdirSync(keys, {recursive: true});
    return stage.startHost(id, {db, port, provider: 'sqlserver', metadata: [rule], project: HOST_PROJECT,
      ...people.host, readyHeaders: people.headers.dana,
      env: {...people.host.env, Encryption__RootKey: crypto.randomBytes(32).toString('base64'), Encryption__KeyDirectory: keys}});
  };

  // The first try. Its three addresses are written through the API before the
  // film, Ada's twice: the same address has to give other bytes each time.
  const aloneDb = stage.database('sqlserver', 'shop-alone', {name: 'ShopFirstTry',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), 'ALTER TABLE customers ALTER COLUMN email NVARCHAR(400) NOT NULL;\n']});
  const alone = await encryptingHost('alone', {db: aloneDb, port: PORTS.alone, rule: ALONE});
  stage.consoleActions({db: aloneDb, graphql: alone.graphql, people});
  stage.actions['alone-dana'] = stage.actions['graphql-dana'];
  stage.actions['sql-alone'] = stage.actions['sql-rows'];
  const ada = async () => {
    const answer = await stage.actions['alone-dana']({query: 'mutation {\n  a: customers(update: { id: 1, email: "ada@example.com" })\n  b: customers(update: { id: 2, email: "ben@example.com" })\n  c: customers(update: { id: 3, email: "chloe@example.com" })\n}'});
    if (answer.errors) throw new Error(`the first try's addresses are not written: ${JSON.stringify(answer.errors)}`);
    return (await stage.actions['sql-alone']({sql: 'SELECT email FROM customers WHERE id = 1'})).rows[0].email;
  };
  if (await ada() === await ada()) throw new Error("writing Ada's address twice gave the same ciphertext");

  const host = await encryptingHost('host', {db, port: PORTS.host, rule: RULE});
  stage.consoleActions({db, graphql: host.graphql, people});

  // The last lookup by email that SQL Server ran, from its own plan cache.
  stage.actions['sql-ran'] = async () => {
    const [line] = db.sql(`SET NOCOUNT ON;
SELECT TOP 1 REPLACE(REPLACE(t.text, CHAR(10), ' '), CHAR(13), ' ')
FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) a
WHERE a.attribute = 'dbid' AND a.value = DB_ID() AND t.text LIKE '%email_bidx] = @p0%' AND t.text NOT LIKE '%dm_exec%' ORDER BY s.last_execution_time DESC
GO
`).split('\n').filter((l) => l.trim());
    if (!line) throw new Error('SQL Server has no record of the lookup');
    return {text: line.replace(/^\([^)]*(?:\(\d+\))?[^)]*\)(?=SELECT)/, '').replace(/ (?=FROM|WHERE|ORDER BY)/g, '\n')};
  };
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', stage.shownSettings('host'),
    {mark: [RULE], size: 28, collapse: ['ConnectionStrings', 'JwtSettings']})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
