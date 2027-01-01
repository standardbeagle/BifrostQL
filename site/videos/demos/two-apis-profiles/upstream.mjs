// Upstream for two-apis-profiles: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// The quickstart's shop with suppliers and purchase costs. One host: its base
// rules open nothing, `storefront` opens product names and prices, and
// `back-office` opens the cost, the suppliers and price changes for the role
// staff. A request names its profile in the X-BifrostQL-Profile header. Dana
// has the role staff, Sam builds the storefront.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5556), host: 5558};
const METADATA = [
  ':root { policy-default: deny }',
  'dbo.products.cost { visibility: hidden }',
  'dbo.products.supplier_id { visibility: hidden }',
  'dbo.suppliers { visibility: hidden }',
  'dbo.customers { visibility: hidden }',
  'dbo.orders { visibility: hidden }',
  'dbo.order_items { visibility: hidden }',
];
const Profiles = {
  storefront: {allowWidening: true, metadata: ['dbo.products { policy-actions: read }']},
  'back-office': {requireRole: 'staff', allowWidening: true, metadata: ['dbo.products { policy-actions: read, update }',
    'dbo.products.cost { visibility: visible }', 'dbo.products.supplier_id { visibility: visible }',
    'dbo.suppliers { visibility: visible; policy-actions: read }', 'dbo.customers { visibility: visible; policy-actions: read }']},
};

await runUpstream('two-apis-profiles', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST_PROJECT]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'suppliers.sql')]});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['staff']},
    sam: {name: 'Sam', roles: ['storefront']},
  }});
  const settings = {...people.host.settings, BifrostQL: {...people.host.settings.BifrostQL, Profiles}};
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA, project: HOST_PROJECT, readyQuery: '{ __typename }',
    ...people.host, settings, readyHeaders: people.headers.dana});
  stage.consoleActions({db, graphql: host.graphql, people});
  // graphql-<person>-<profile>: the same request with that profile's header.
  for (const [who, headers] of Object.entries(people.headers)) for (const profile of Object.keys(Profiles)) {
    stage.actions[`graphql-${who}-${profile}`] = async ({query}) => (await fetch(host.graphql, {method: 'POST',
      headers: {'Content-Type': 'application/json', ...headers, 'X-BifrostQL-Profile': profile}, body: JSON.stringify({query})})).json();
  }
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  // The file in two views, each readable on its own: the base rules, then the two profiles.
  const shown = stage.shownSettings('host');
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', shown,
    {mark: [METADATA[0]], size: 19, collapse: ['ConnectionStrings', 'Profiles', 'JwtSettings']})});
  stage.routes['/profiles'] = async () => ({body: settingsPage('appsettings.json', 'the same file · only its profiles', {Profiles: shown.BifrostQL.Profiles},
    {mark: [Profiles.storefront.metadata[0], ...Profiles['back-office'].metadata], size: 17})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
