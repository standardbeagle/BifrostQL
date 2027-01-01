// The film's own pages: the four doors of the database, the settings with the
// rules, and the clients beside SQL Server's own rows. Rows and answers were read for this take.
import {escapeHtml as esc} from '../../stage/html.mjs';
import {panesPage} from '../redis-clients/panes.mjs';

const table = ({columns, rows}) => `<table><tr>${columns.map((c) => `<th>${esc(c)}</th>`).join('')}</tr>${rows.map((r) => `<tr data-id="${esc(r[0])}" class="${esc(r[columns.indexOf('region')] ?? '')}">${r.map((v, i) =>
  `<td class="${esc(columns[i])}">${esc(v)}</td>`).join('')}</tr>`).join('')}</table>`;
const TABLE = (size, pad) => `table{border-collapse:collapse;width:100%;font:${size}px/1 'JetBrains Mono','DejaVu Sans Mono',monospace}
  th{text-align:left;color:#8b949e;font-weight:600;font-size:22px;padding:4px 10px ${pad}px;border-bottom:2px solid #2f3947}
  td{padding:${pad}px 10px;border-bottom:1px solid #1c2330;white-space:nowrap;transition:background .3s,color .3s}
  .west td.region{color:#79c0ff}.east td.region{color:#ffa657}
  .on-email td.email{background:rgba(88,166,255,.18);color:#a5d6ff}.on-region td.region{background:rgba(88,166,255,.14)}
  .on-west tr.west{background:rgba(88,166,255,.18)}.on-east tr.east{background:rgba(255,166,87,.2)}tr.on.west{background:rgba(88,166,255,.24)}tr.on.east{background:rgba(255,166,87,.24)}`;
// window.light('customers'|'orders', cls) marks a column or a login's rows; window.order(id) one order.
const LIGHT = `<script>window.light = (id, cls) => { document.querySelector('#' + id + ' table').className = cls || ''; };
  window.order = (id) => document.querySelectorAll('#orders tr').forEach((r) => r.classList.toggle('on', r.dataset.id === String(id)));</script></body>`;

// The customers table, and under it the settings that close its email column.
export const rulesPage = ({customers}) => panesPage({title: 'Shop', grid: '284px 1fr/1fr', size: 21,
  panes: [{id: 'customers', name: 'dbo.customers', sub: 'SQL Server'}, {id: 'settings', name: 'appsettings.json', sub: 'the BifrostQL host'}],
  extra: {customers: table(customers)}, css: `.body{padding:16px 14px}#settings .body{line-height:1.6}${TABLE(25, 12)}`}).replace('</body>', LIGHT);

// The four doors of one database, each with its client. window.on(i) lights a
// door, window.rules() gives each its own rule list, window.leak() shows the one
// that was forgotten, window.bifrost() puts BifrostQL and its one list in front,
// window.priya() signs Priya in and window.client(i) lights a client.
export function toolsPage({email}) {
  const doors = [['GraphQL', 'a query'], ['Postgres', 'psql'], ['Redis', 'redis-cli'], ['gRPC', 'grpcurl']];
  const last = doors.length - 1, forgot = (i) => (i === last ? ' forgot' : '');
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  #priya{position:absolute;top:22px;left:0;right:0;text-align:center;font-size:30px;font-weight:800;opacity:0;transition:opacity .4s}#priya span{color:#79c0ff;font-weight:600;font-size:25px;margin-left:16px}#priya.on{opacity:1}
  .doors,.wires{position:absolute;left:20px;right:20px;display:grid;grid-template-columns:repeat(4,1fr);gap:16px}.doors{top:88px}
  .door{height:292px;box-sizing:border-box;border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:22px 14px;text-align:center;opacity:.2;transition:opacity .35s,border-color .35s}
  .door.on{opacity:1}.door h2{margin:0;font-size:36px}.door p{display:inline-block;margin:6px 0 0;padding:4px 16px;border-radius:8px;color:#9aa4b0;font:600 25px 'JetBrains Mono','DejaVu Sans Mono',monospace;transition:background .35s,color .35s}
  .door p.on{background:rgba(88,166,255,.22);color:#a5d6ff}
  .rule{margin-top:20px;border:2px solid #3fb950;border-radius:10px;padding:10px 4px;color:#7ee787;font-weight:600;opacity:0;transition:opacity .35s}.rules .rule{opacity:1}
  .email{margin-top:14px;font:600 23px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#ff7b72;opacity:0;transition:opacity .35s}
  .leak .forgot{border-color:#f85149}.leak .forgot .rule{border:2px dashed #f85149;color:#ff7b72}.leak .forgot .email{opacity:1}
  .wires{top:380px;height:170px}.wire{width:3px;margin:0 auto;background:#2f3947}.leak .wire.forgot{background:#f85149}
  .bar{position:absolute;left:40px;right:40px;height:84px;box-sizing:border-box;border:2px solid #58a6ff;border-radius:14px;background:#0d1117;text-align:center;font-size:30px;font-weight:800;line-height:80px}.bar span{color:#9aa4b0;font-weight:500;font-size:25px;margin-left:16px}
  #db{top:550px}#bifrost{top:424px;border-color:#3fb950;background:#0f2417;opacity:0;transform:translateY(-16px);transition:opacity .4s,transform .4s}#bifrost span{color:#7ee787}#bifrost.on{opacity:1;transform:none}
  </style></head><body><div id="priya">Priya<span>west-region support</span></div>
  <div class="doors">${doors.map(([name, client], i) => `<div class="door${forgot(i)}"><h2>${name}</h2><p>${client}</p><div class="rule">${i === last ? '<s>rule</s> forgotten' : 'its own rules'}</div><div class="email">${i === last ? esc(email) : ''}</div></div>`).join('')}</div>
  <div class="wires">${doors.map((_, i) => `<div class="wire${forgot(i)}"></div>`).join('')}</div>
  <div class="bar" id="bifrost">BifrostQL<span>the rules, in one place</span></div><div class="bar" id="db">SQL Server<span>customers, emails, orders</span></div>
  <script>const all = (s) => document.querySelectorAll(s), b = document.body.classList;
  window.on = (i) => all('.door')[i].classList.add('on');
  window.rules = () => b.add('rules');
  window.leak = () => b.add('leak');
  window.bifrost = () => { b.remove('rules', 'leak'); document.getElementById('bifrost').classList.add('on'); };
  window.priya = () => document.getElementById('priya').classList.add('on');
  window.client = (i) => all('.door p')[i].classList.add('on');</script></body></html>`;
}

const DOORS = {
  graphql: {id: 'graphql', name: 'GraphQL', sub: 'signed in as west'}, psql: {id: 'psql', name: 'psql', sub: 'signed in as west'},
  redis: {id: 'redis', name: 'redis-cli', sub: 'signed in as west'}, grpc: {id: 'grpc', name: 'gRPC, with grpcurl', sub: 'signed in as west'},
  sql: {id: 'sql', name: 'SQL Server', sub: 'sqlcmd'},
};
const doors = (names, grid, size, css = '') => () => panesPage({title: 'Shop', grid, size, css, panes: names.map((n) => DOORS[n])});
export const DOOR_PAGES = {
  '/graphql': doors(['graphql'], '1fr/1fr', 29, 'main{padding:56px 14px}.body{padding:26px 18px;line-height:1.5}'),
  '/psql': doors(['psql'], '1fr/1fr', 29, 'main{padding:40px 14px}.body{padding:22px 18px;line-height:1.45}'),
  '/guess': doors(['psql', 'graphql'], '1fr 1fr/1fr', 23, '.body{padding:18px 12px;line-height:1.55}'),
  '/both': doors(['psql', 'graphql'], '1.45fr 1fr/1fr', 25, '.body{padding:14px 12px;line-height:1.4}'),
  '/after': doors(['redis', 'sql'], '1fr 1fr/1fr', 27, '.body{padding:26px 18px;line-height:1.5}'),
  '/fields': doors(['redis', 'grpc'], '1fr 2.3fr/1fr', 23, '.body{padding:18px 12px;line-height:1.5}'),
};

// SQL Server's orders above, a client below.
export const ordersPage = (door, {orders}) => panesPage({title: 'Shop', grid: '288px 1fr/1fr', size: 22,
  panes: [{id: 'orders', name: 'dbo.orders', sub: 'SQL Server'}, DOORS[door]],
  extra: {orders: table(orders)}, css: `.body{padding:8px 14px}#${door} .body{padding:14px;line-height:1.35}${TABLE(24, 6)}`}).replace('</body>', LIGHT);
