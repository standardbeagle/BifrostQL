// The film's own pages: the way the packing service gets its orders, the host's
// setup, and the terminals. Every value on them was read from SQL Server, the
// host or a client for this take.
import {escapeHtml as esc} from '../../stage/html.mjs';
import {panesPage} from './panes.mjs';

const table = (columns, rows) => `<table><tr>${columns.map((c) => `<th>${esc(c)}</th>`).join('')}</tr>${rows.map((r) =>
  `<tr data-id="${esc(r[0])}" class="${esc(r[columns.indexOf('region')])}">${r.map((v, i) => `<td class="${esc(columns[i])}">${esc(v)}</td>`).join('')}</tr>`).join('')}</table>`;
const TABLE = `table{border-collapse:collapse;width:100%;font:22px/1 'JetBrains Mono','DejaVu Sans Mono',monospace}
  th{text-align:left;color:#8b949e;font-weight:600;padding:8px 8px 14px;border-bottom:2px solid #2f3947}
  td{padding:20px 8px;border-bottom:1px solid #1c2330;white-space:nowrap}tr{transition:background .3s}
  .west td.region{color:#79c0ff}.east td.region{color:#ffa657}`;

// The packing service on the left, SQL Server's orders on the right, and what
// stands between them. window.step(name) shows the next part.
export function pathPage({columns, rows}) {
  const file = (id, name, what) => `<div class="file" id="${id}"><b>${name}</b><span>${what}</span><em>and again</em></div>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  .box{position:absolute;box-sizing:border-box;border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:22px 20px;transition:opacity .4s,border-color .4s,transform .4s,box-shadow .4s}
  .box h2{margin:0;font-size:28px}.box p{margin:4px 0 0;color:#9aa4b0;font-size:22px}
  #packing{left:24px;top:110px;width:264px;height:500px}#packing strong{display:block;margin-top:120px;font-size:27px;line-height:1.35;opacity:0;transition:opacity .4s}#packing strong i{font-style:normal;color:#79c0ff}
  .need #packing strong{opacity:1}.served #packing{border-color:#3fb950}
  #sql{right:24px;top:110px;width:456px;height:500px}#sql table{margin-top:26px}.sql #sql{border-color:#58a6ff;box-shadow:0 0 0 4px rgba(88,166,255,.25)}.changes #sql{border-color:#ffa657;box-shadow:0 0 0 4px rgba(255,166,87,.25)}
  #slot{left:360px;top:110px;width:368px;height:500px;border-style:dashed;background:none;opacity:0}.slot #slot{opacity:1}
  .file{position:absolute;left:16px;right:16px;height:116px;box-sizing:border-box;border:2px solid #2f3947;border-radius:10px;background:#161b22;padding:20px 18px;opacity:0;transform:translateY(14px);transition:opacity .4s,transform .4s,border-color .4s}
  .file b{display:block;font-size:26px}.file span{color:#9aa4b0}.file em{position:absolute;right:16px;top:42px;font-style:normal;font-weight:600;color:#ffa657;opacity:0;transition:opacity .4s}
  #proto{top:94px}#service{top:224px}#queries{top:354px}.proto #proto,.service #service,.queries #queries{opacity:1;transform:none}.changes .file{border-color:#ffa657}.changes .file em{opacity:1}
  #bifrost{left:360px;top:220px;width:368px;height:280px;border-color:#58a6ff;opacity:0;transform:translateY(20px)}.bifrost #bifrost{opacity:1;transform:none}.bifrost #slot{opacity:0}
  #bifrost h2{font-size:36px}#bifrost strong{display:block;font-size:26px;opacity:0;transition:opacity .4s;margin-top:26px;color:#7ee787}#bifrost strong+strong{margin-top:10px}.schema #schema,.served #grpc{opacity:1}
  .arrow{position:absolute;top:330px;width:72px;text-align:center;font-size:44px;line-height:1;color:#58a6ff;opacity:0;transition:opacity .4s}.served #a1,.schema #a2{opacity:1}#a1{left:288px}#a2{left:728px}
  ${TABLE}</style></head><body>
  <div class="box" id="packing"><h2>Packing service</h2><p>Priya's</p><strong>needs orders<br>over <i>gRPC</i></strong></div>
  <div class="box" id="slot"><h2>An orders service</h2>${file('proto', 'A .proto file', 'the contract')}${file('service', 'A service', 'the code')}${file('queries', 'Its queries', 'the SQL')}</div>
  <div class="arrow" id="a1">→</div><div class="box" id="bifrost"><h2>BifrostQL</h2><p>a .NET library</p><strong id="schema">reads the schema</strong><strong id="grpc">serves gRPC</strong></div><div class="arrow" id="a2">→</div>
  <div class="box" id="sql"><h2>dbo.orders</h2><p>SQL Server, Sam's</p>${table(columns, rows)}</div>
  <script>window.step = (...names) => document.body.classList.add(...names);
  window.overflow = () => [...document.querySelectorAll('.box,.file')].filter((b) => b.scrollHeight > b.clientHeight + 1 || b.scrollWidth > b.clientWidth + 1).map((b) => b.id);</script></body></html>`;
}

// Program.cs from the first BifrostQL line on, and the rule.
export const setupPage = () => panesPage({title: 'Shop', grid: '1fr 158px/1fr', size: 23,
  panes: [{id: 'program', name: 'Program.cs', sub: "Sam's host"}, {id: 'settings', name: 'appsettings.json', sub: 'the same host'}]});

export const listPage = () => panesPage({title: 'Shop', grid: '114px 1fr/1fr', size: 21, css: '#token .body{padding:12px 14px}',
  panes: [{id: 'token', name: '$WEST', sub: 'what the token says'}, {id: 'cli', name: 'grpcurl', sub: ''}]});

// The description of a row, and beside it the manifest. window.show(id) brings a pane in.
export const describePage = () => panesPage({title: 'Shop', grid: '1fr/1fr 500px', size: 25,
  css: '#manifest .body{font-size:19px}#manifest{opacity:0;transform:translateX(30px);transition:opacity .4s,transform .4s}#manifest.on{opacity:1;transform:none}',
  panes: [{id: 'cli', name: 'grpcurl', sub: 'signed in as west'}, {id: 'manifest', name: 'grpc-manifest.json', sub: "in Sam's repo"}]})
  .replace('</body>', `<script>window.show = (id) => document.getElementById(id).classList.add('on');</script></body>`);

// window.order(id) lights an order's row.
export const ordersPage = ({columns, rows}) => panesPage({title: 'Shop', grid: '1fr/470px 1fr', size: 23,
  panes: [{id: 'orders', name: 'dbo.orders', sub: 'SQL Server'}, {id: 'cli', name: 'grpcurl', sub: 'signed in as west'}],
  extra: {orders: table(columns, rows)},
  css: `${TABLE}#orders .body{padding:20px 16px}table{font-size:26px}td{padding:32px 10px}tr.ok{background:rgba(63,185,80,.2)}tr.on{background:rgba(255,166,87,.22)}`})
  .replace('</body>', `<script>window.order = (id, cls) => document.querySelectorAll('tr').forEach((r) => { r.classList.remove('on', 'ok'); if (r.dataset.id === String(id)) r.classList.add(cls); });</script></body>`);

export const buildPage = () => panesPage({title: 'Shop', grid: '1fr/1fr', size: 27, css: 'main{padding:80px 14px}.body{padding:30px 20px;line-height:1.6}',
  panes: [{id: 'cli', name: 'Terminal', sub: "in Priya's packing service"}]});

export const clientPage = () => panesPage({title: 'Shop', grid: '1fr 168px/1fr', size: 21,
  panes: [{id: 'code', name: 'client.py', sub: "Priya's packing service"}, {id: 'cli', name: 'Terminal', sub: ''}]});

export const changePage = () => panesPage({title: 'Shop', grid: '114px 146px 1fr/1fr 1fr', size: 22, css: '#sql,#host{grid-column:1/3}#sql .body,#host .body{font-size:24px}#before,#after{transition:opacity .3s}',
  panes: [{id: 'sql', name: 'SQL Server', sub: 'sqlcmd'}, {id: 'host', name: "Sam's host", sub: ''}, {id: 'before', name: 'ordersRow', sub: 'before'}, {id: 'after', name: 'ordersRow', sub: 'after the restart'}]});

export const oldClientPage = () => panesPage({title: 'Shop', grid: '1fr/1fr 520px', size: 26, css: 'main{padding:70px 14px}.body{padding:24px 16px;line-height:1.6}#contract .body{font-size:24px}',
  panes: [{id: 'cli', name: 'Terminal', sub: "Priya's old client"}, {id: 'contract', name: 'ordersRow', sub: 'the host now'}]});
