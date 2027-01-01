// Upstream for delete-history-too: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// The quickstart's shop with soft delete and change history on customers. The
// `pass` action restarts the host with `retain: 30d`, which runs a purge pass
// at start, and answers with the pass's own log line.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5551), host: 5553};
const demo = (name, file) => path.join(here, '..', name, 'db', file);
const ROOT = ':root { history-table: dbo.__history; user-audit-key: user_id }';
const CUSTOMERS = 'dbo.customers { soft-delete: deleted_at; soft-delete-by: deleted_by; soft-delete-hard-role: purge_admin; history: enabled';
const RETAIN = [ROOT, `${CUSTOMERS}; retain: 30d }`];

await runUpstream('delete-history-too', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST_PROJECT]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [demo('quickstart', 'shop.sql'), demo('price-history', 'history.sql'), demo('delete-history-too', 'customers.sql')]});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['manager']},
    petra: {name: 'Petra', roles: ['purge_admin']},
  }});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [ROOT, `${CUSTOMERS} }`], project: HOST_PROJECT,
    ...people.host, readyHeaders: people.headers.dana,
    settings: {...people.host.settings, Logging: {LogLevel: {Default: 'Warning', 'BifrostQL.Core.Modules.Retention.RetentionPurgeEngine': 'Information'}}}});
  stage.consoleActions({db, graphql: host.graphql, people});

  stage.actions['pass'] = async () => {
    await stage.restartHost('host', {metadata: RETAIN}); // a new log per start
    for (let i = 0; i < 150; i++) {
      const line = fs.readFileSync(path.join(stage.workDir, 'host.log'), 'utf8').split('\n').find((l) => l.includes('Retention purge pass finished:'));
      if (line) return {text: line.trim()};
      await new Promise((r) => setTimeout(r, 100));
    }
    throw new Error('no purge pass within 15 s of the restart');
  };
  stage.actions['age'] = async () => { db.sql("UPDATE customers SET deleted_at = DATEADD(day, -31, deleted_at) WHERE deleted_at IS NOT NULL\nGO\n"); return {text: 'ok'}; };

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', stage.shownSettings('host'),
    {mark: RETAIN, size: 26, collapse: ['ConnectionStrings', 'JwtSettings']})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
