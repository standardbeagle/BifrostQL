// Upstream for clear-personal-fields: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// The quickstart's shop with change history and soft delete on customers, whose
// email only a manager reads. The `pass` action restarts the host with the
// `clear-columns` and `retain` rules, which runs a retention pass at start, and
// answers with the pass's own log line.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5591), host: 5593};
const demo = (name, file) => path.join(here, '..', name, 'db', file);
const ROOT = ':root { history-table: dbo.__history; user-audit-key: user_id }';
const EMAIL = 'dbo.customers.email { read-requires: manager }';
const CUSTOMERS = 'dbo.customers { soft-delete: deleted_at; soft-delete-by: deleted_by; soft-delete-hard-role: purge_admin; history: enabled; policy-actions: read, update[manager], delete[manager]';
const CLEAR = 'dbo.customers { clear-columns: name, email; clear-after: 30d after closed_at }';
const RETAIN = 'dbo.customers { retain: 30d }';

await runUpstream('clear-personal-fields', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST_PROJECT]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [demo('quickstart', 'shop.sql'), demo('price-history', 'history.sql'), demo('clear-personal-fields', 'accounts.sql')]});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['manager']},
    sam: {name: 'Sam', roles: ['packing']},
  }});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [ROOT, `${CUSTOMERS} }`, EMAIL], project: HOST_PROJECT,
    ...people.host, readyHeaders: people.headers.dana,
    settings: {...people.host.settings, Logging: {LogLevel: {Default: 'Warning', 'BifrostQL.Core.Modules.Retention.RetentionPurgeEngine': 'Information'}}}});
  stage.consoleActions({db, graphql: host.graphql, people});

  stage.actions['pass'] = async () => {
    await stage.restartHost('host', {metadata: [ROOT, `${CUSTOMERS} }`, EMAIL, CLEAR, RETAIN]}); // a new log per start
    for (let i = 0; i < 150; i++) {
      const line = fs.readFileSync(path.join(stage.workDir, 'host.log'), 'utf8').split('\n').find((l) => l.includes('Retention purge pass finished:'));
      if (line) return {text: line.trim()};
      await new Promise((r) => setTimeout(r, 100));
    }
    throw new Error('no retention pass within 15 s of the restart');
  };
  stage.actions['age'] = async () => {
    db.sql('UPDATE customers SET closed_at = DATEADD(day, -31, closed_at), deleted_at = DATEADD(day, -31, deleted_at)\nGO\n');
    return {text: 'ok'};
  };

  // SQL Server's own answer to deleting Ada's row: its error, less the generated
  // names of the constraint and the test database.
  stage.actions['delete-ada'] = async () => {
    let out;
    try { out = db.sql('DELETE FROM customers WHERE id = 1\nGO\n'); } catch (err) { out = err.message; }
    const text = out.replace(/\s+/g, ' ').match(/Msg 547,.*?column '\w+'\./)?.[0];
    if (!text) throw new Error(`SQL Server did not refuse the delete: ${out}`);
    return {text: text.replace(/"FK__[^"]*"/, '"…"').replace(/database "[^"]*"/, 'database "…"').replace(/, Server [^,]+,/, ',')};
  };

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/settings'] = async () => {
    const shown = stage.shownSettings('host');
    return {body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', shown,
      {mark: [EMAIL, CLEAR, RETAIN].filter((rule) => JSON.stringify(shown).includes(rule)), size: 24, collapse: ['ConnectionStrings', 'JwtSettings']})};
  };
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
