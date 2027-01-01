// Upstream for deleted-not-gone: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// The quickstart's shop with soft delete and a seven-day undo window on products.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5546), host: 5548};
const demo = (name, file) => path.join(here, '..', name, 'db', file);
const METADATA = [
  ':root { user-audit-key: user_id; history-table: dbo.__history }',
  'dbo.products { soft-delete: deleted_at; soft-delete-by: deleted_by; history: enabled; deferrable: enabled; undo-window: 7d; concurrency-token: version }',
  'dbo.change_sets { policy-actions: read }',
];

await runUpstream('deleted-not-gone', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST_PROJECT]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [demo('quickstart', 'shop.sql'), demo('price-history', 'history.sql'), demo('deleted-not-gone', 'undo.sql')]});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['manager']},
  }});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA, project: HOST_PROJECT,
    ...people.host, readyHeaders: people.headers.dana});
  stage.consoleActions({db, graphql: host.graphql, people});

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', stage.shownSettings('host'),
    {mark: METADATA, size: 26, collapse: ['ConnectionStrings', 'JwtSettings']})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
