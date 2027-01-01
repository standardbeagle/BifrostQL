// Upstream for n-plus-one: the quickstart's shop with exactly a hundred orders,
// and one app (hosts/OrdersHost) that answers its order list twice: once with
// code someone wrote by hand with Dapper, once through BifrostQL.
//   orders   the list's rows, from either way (the page draws what came back)
//   trips    what SQL Server ran for each, by its own statistics
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, gql, runUpstream} from '../../stage/stage.mjs';
import {consolePage, sourcePage} from '../../stage/console-page.mjs';
import {countQueries, tripsPage} from '../../stage/queries.mjs';
import {ordersPage} from './orders-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5371);
const HOST = 'site/videos/hosts/OrdersHost';
const SHOP = path.join(here, '..', 'quickstart', 'db', 'shop.sql');
// Ninety-five more orders by thirty customers, two items each.
const MORE = `SET NOCOUNT ON;
SELECT TOP (95) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i INTO #n FROM sys.all_objects;
DECLARE @names TABLE (i INT IDENTITY, name NVARCHAR(100));
INSERT INTO @names (name) VALUES ('Dan Reyes'),('Elsa Lind'),('Femi Ade'),('Grace Cho'),('Hugo Marsh'),('Ines Costa'),('Jon Beck'),('Kira Novak'),('Liam Roth'),
  ('Mona Sayed'),('Nils Berg'),('Olga Petrov'),('Pam Doyle'),('Quinn Hale'),('Rosa Diaz'),('Sven Holm'),('Tara Singh'),('Uma Patel'),('Vic Stone'),('Wanda Kay'),
  ('Xavi Mora'),('Yara Nassar'),('Zoe Finch'),('Arlo West'),('Bea Lowe'),('Cal Nash'),('Dina Frost');
INSERT INTO customers (name, email) SELECT name, LOWER(LEFT(name, CHARINDEX(' ', name) - 1)) + '@example.com' FROM @names ORDER BY i;
INSERT INTO orders (customer_id, region, status) SELECT (i * 7) % 30 + 1, IIF(i % 2 = 0, 'west', 'east'), IIF(i % 3 = 0, 'shipped', 'open') FROM #n ORDER BY i;
INSERT INTO order_items (order_id, product_id, quantity) SELECT id, id % 3 + 1, 1 FROM orders WHERE id > 5 UNION ALL SELECT id, (id + 1) % 3 + 1, 2 FROM orders WHERE id > 5;
GO
`;
const LIST = '{ orders(limit: 100, sort: [id_asc]) { data { id status customers { name } } } }';
const WITH_ITEMS = (limit) => `{ orders(limit: ${limit}, sort: [id_asc]) { data { id status customers { name } order_items { data { quantity products { name } } } } } }`;

await runUpstream('n-plus-one', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [SHOP, MORE]});
  const app = await stage.startHost('app', {db, port: 5372, project: HOST});

  const byHand = async (route) => {
    const res = await fetch(`${app.url}${route}`);
    if (!res.ok) throw new Error(`${route}: HTTP ${res.status} ${(await res.text()).slice(0, 300)}`);
    return (await res.json()).map((o) => ({id: o.id, status: o.status, customer: o.customer.name, items: o.items.map((i) => `${i.quantity} ${i.product.name}`)}));
  };
  const viaGraphql = async (query) => (await gql(app.graphql, query)).orders.data
    .map((o) => ({id: o.id, status: o.status, customer: o.customers.name, items: (o.order_items?.data || []).map((i) => `${i.quantity} ${i.products.name}`)}));
  const ways = {
    hand: () => byHand('/api/orders'), 'hand-items': () => byHand('/api/orders-with-items'),
    graphql: () => viaGraphql(LIST), 'graphql-items': () => viaGraphql(WITH_ITEMS(100)), 'graphql-10': () => viaGraphql(WITH_ITEMS(10)),
  };
  stage.actions.orders = async ({way}) => ({orders: await ways[way]()});
  stage.actions.graphql = async ({query}) => (await fetch(app.graphql, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query})})).json();

  const trips = {};
  stage.actions.trips = async () => {
    for (const way of Object.keys(ways)) trips[way] = await countQueries(db, {title: way, limit: way === 'graphql-10' ? 10 : 100}, ways[way]);
    return trips;
  };

  const code = fs.readFileSync(path.join(REPO, HOST, 'HandWritten.cs'), 'utf8').replace(/\r/g, '').split('\n');
  const from = code.findIndex((l) => l.includes('WithCustomers(SqlConnection')) + 1;
  const to = code.findIndex((l, i) => i > from && l === '    }') + 1;
  const sides = (list, items) => [
    {name: 'Written by hand', sub: items ? 'orders, customers, items, products' : 'orders and customers', run: trips[list]},
    {name: 'BifrostQL', sub: items ? 'orders, customers, items, products' : 'orders and customers', run: trips[list.replace('hand', 'graphql')]},
  ];
  stage.routes['/orders'] = async () => ({body: ordersPage()});
  stage.routes['/code'] = async () => ({body: sourcePage('HandWritten.cs', 'the order list, written by hand', code.join('\n'), [[from, to]], {size: 24, mark: ['QueryAsync<Order>', 'foreach', 'QuerySingleAsync<Customer>']})});
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8').replace(/\r/g, '');
  stage.routes['/setup'] = async () => ({body: sourcePage('Program.cs', 'the same app', program, [[6, program.trimEnd().split('\n').length]], {size: 24, mark: ['DbConnFactoryResolver.Register', 'AddBifrostQL', 'UseBifrostQL']})});
  stage.routes['/more-rows'] = async () => ({body: tripsPage([10, 100].map((n) => ({name: `BifrostQL, ${n} orders`, sub: 'orders, customers, items, products', run: trips[n === 10 ? 'graphql-10' : 'graphql-items']})))});
  stage.routes['/trips'] = async () => ({body: tripsPage(sides('hand', false), {why: ['1 query for the list', '+ 1 query for each of its 100 orders']})});
  stage.routes['/trips-items'] = async () => ({body: tripsPage(sides('hand-items', true), {why: ['Each of the 100 orders asks for its customer and its lines.', 'Each of the 197 lines asks for its product.']})});
  stage.serveFrame(PORT, {main: '/orders', title: 'Shop'});
});
