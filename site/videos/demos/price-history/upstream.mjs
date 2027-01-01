// Upstream for price-history: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// The quickstart's shop and the history table. The host records who changed a
// product's name or price; Dana and Sam both sign in with a real token.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5541), host: 5543};
const demo = (name, file) => path.join(here, '..', name, 'db', file);
const METADATA = [
  ':root { history-table: dbo.__history; user-audit-key: user_id }',
  'dbo.products { history: enabled; history-columns: name,price }',
];

await runUpstream('price-history', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST_PROJECT]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [demo('quickstart', 'shop.sql'), demo('price-history', 'history.sql'), demo('price-history', 'stock.sql')]});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['manager']},
    sam: {name: 'Sam', roles: ['sales']},
  }});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA, project: HOST_PROJECT,
    ...people.host, readyHeaders: people.headers.dana});
  stage.consoleActions({db, graphql: host.graphql, people});

  // The opening shows the price as it stands later in the story, set before any trail exists.
  stage.actions['hook'] = async ({price}) => { db.sql(`UPDATE products SET price = ${Number(price)} WHERE id = 1\nGO\n`); return {ok: true}; };
  // The one statement somebody runs in SQL, then the row.
  stage.actions['sql-price'] = async () => {
    db.sql('UPDATE products SET price = 1.00 WHERE id = 1\nGO\n');
    return stage.actions['sql-rows']({sql: 'SELECT id, name, price FROM products WHERE id = 1'});
  };
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', stage.shownSettings('host'),
    {mark: METADATA, size: 26, collapse: ['ConnectionStrings', 'JwtSettings']})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
