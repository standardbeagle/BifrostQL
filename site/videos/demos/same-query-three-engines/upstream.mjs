// Upstream for same-query-three-engines: the quickstart's shop in a SQL Server,
// a PostgreSQL and a MySQL database, and one build of the repository's host
// started once for each, with only the provider and the connection string changed.
//   settings   the two settings each host was started with (passwords hidden)
//   ask        {query}: the same request text to all three, answers as raw text
//   by-hand    the hand-written SQL, run on each database
//   written    every SELECT BifrostQL wrote for the last request, from each host's log
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {enginesPage} from './engines-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5391);
const SHOP = path.join(here, '..', 'quickstart', 'db', 'shop.sql');
const ENGINES = [
  {id: 'sqlserver', name: 'SQL Server', schema: SHOP, hand: "SELECT [id], [customer_id]\nFROM [orders]\nWHERE [status] = 'open'\nORDER BY [id] DESC\nOFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY"},
  {id: 'postgres', name: 'PostgreSQL', schema: path.join(here, 'db', 'shop-postgres.sql'), hand: "SELECT \"id\", \"customer_id\"\nFROM \"orders\"\nWHERE \"status\" = 'open'\nORDER BY \"id\" DESC\nLIMIT 10"},
  {id: 'mysql', name: 'MySQL', schema: path.join(here, 'db', 'shop-mysql.sql'), hand: "SELECT `id`, `customer_id`\nFROM `orders`\nWHERE `status` = 'open'\nORDER BY `id` DESC\nLIMIT 10"},
];

await runUpstream('same-query-three-engines', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: ['src/BifrostQL.Host']});
  const shops = [];
  for (const [i, e] of ENGINES.entries()) {
    const db = stage.database(e.id, 'shop', {name: 'Shop', schema: [e.schema]});
    const host = await stage.startHost(e.id, {db, port: PORT + 1 + i, provider: e.id,
      settings: {Logging: {LogLevel: {Default: 'Warning', 'Microsoft.Hosting.Lifetime': 'Information', BifrostQL: 'Debug'}}, // SQL is logged at Debug only
        BifrostQL: {Logging: {LogSql: true}}}});
    shops.push({...e, db, host, log: path.join(stage.workDir, `${e.id}.log`), from: 0});
  }
  stage.actions.settings = async () => shops.map(({name, host, db, log}) => {
    const set = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    // What is left without the two settings has to be the same file for all three.
    const rest = JSON.stringify({...set, ConnectionStrings: null, BifrostQL: {...set.BifrostQL, Provider: null}});
    const listening = fs.readFileSync(log, 'utf8').match(/Now listening on: \S+/)[0];
    return {name, rest, listening, provider: set.BifrostQL.Provider, connection: db.display.replace(/((?:User Id|Username)=)[^;]*/i, '$1•••')};
  });
  stage.actions['by-hand'] = async () => shops.map(({name, hand, db, id}) => ({name, sql: hand,
    ids: db.sql(id === 'sqlserver' ? `SET NOCOUNT ON;\n${hand};\nGO\n` : `${hand};`).split('\n').map((l) => l.trim().match(/^\d+/)?.[0]).filter(Boolean).map(Number)}));
  stage.actions.ask = async ({query}) => Promise.all(shops.map(async (s) => {
    s.from = fs.statSync(s.log).size;
    const r = await fetch(s.host.graphql, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query})});
    return {name: s.name, text: await r.text()};
  }));
  // The console logger writes from a queue of its own, so the answer can be back before its SQL is in the log.
  const logged = async (s) => {
    for (const end = Date.now() + 5000; ; await new Promise((r) => setTimeout(r, 50))) {
      const log = fs.readFileSync(s.log).subarray(s.from).toString('utf8');
      if (/(?:Slow query|Query completed): /.test(log)) return log;
      if (Date.now() > end) throw new Error(`${s.name} logged no finished query in 5 s`);
    }
  };
  stage.actions.written = async () => Promise.all(shops.map(async (s) => {
    const log = await logged(s);
    // One log entry holds the whole batch. A joined statement reads its table last, after the keys it was joined on.
    const batches = [...log.matchAll(/Query executing: .*?Sql=(SELECT[\s\S]*?)(?= CorrelationId=|\n\S|$)/g)].map((m) => m[1]);
    const table = (sql) => [...sql.matchAll(/(?:FROM|JOIN) (?:[\["`]?\w+[\]"`]?\.)?[\["`](\w+)[\]"`]/g)].map((m) => m[1]);
    return {name: s.name, statements: batches.flatMap((b) => b.split(/;\s*(?=SELECT)/)).map((sql) => ({table: table(sql).at(-1), sql: sql.trim().replace(/;$/, '')}))};
  }));
  stage.routes['/engines'] = async () => ({body: enginesPage()});
  stage.serveFrame(PORT, {main: '/engines', title: 'Shop'});
});
