// Upstream for same-query-two-people: the engine spawns this, waits for the
// frame page on PORT, records, then SIGTERMs it.
//
// The quickstart's shop with a purchase cost per product and a sales rep per
// order (db/roles.sql). Two hosts serve it with auth on: `open` has no rules
// (the film's opening), `host` has the five rules the film shows. Dana is a
// manager, Sam sells; every request carries their real token.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5521), host: 5523, open: 5524};
const COST = 'dbo.products.cost { read-requires: manager }';
const ORDERS = 'dbo.orders { policy-actions: read, update, delete[manager]; policy-row-scope: sales_rep = {user_id}; policy-row-scope-exempt: manager }';
const METADATA = [
  ':root { policy-default: deny }',
  'dbo.customers { policy-actions: read }',
  'dbo.products { policy-actions: read, update[manager] }',
  COST,
  ORDERS,
];

await runUpstream('same-query-two-people', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST_PROJECT]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'roles.sql')]});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['manager']},
    sam: {name: 'Sam', roles: ['sales']},
  }});
  const start = (id, port, metadata) => stage.startHost(id, {db, port, provider: 'sqlserver', metadata, project: HOST_PROJECT,
    ...people.host, readyHeaders: people.headers.dana});
  const open = await start('open', PORTS.open, []);
  const host = await start('host', PORTS.host, METADATA);
  stage.consoleActions({db, graphql: open.graphql, people});
  stage.actions['graphql-open-sam'] = stage.actions['graphql-sam'];
  stage.consoleActions({db, graphql: host.graphql, people});

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', stage.shownSettings('host'),
    {mark: [COST, ORDERS], size: 24, collapse: ['ConnectionStrings', 'JwtSettings']})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
