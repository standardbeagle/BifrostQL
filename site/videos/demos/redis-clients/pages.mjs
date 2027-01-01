// The film's own pages: the products table, the copy and its label, the way a
// label gets its price, the host's setup, and the three terminals. Every value on
// them was read from SQL Server, Redis or BifrostQL for this take.
import {escapeHtml as esc} from '../../stage/html.mjs';
import {panesPage} from './panes.mjs';

const table = (columns, rows, cls = () => '') => `<table><tr>${columns.map((c) => `<th>${esc(c)}</th>`).join('')}</tr>${rows.map((r) =>
  `<tr data-id="${esc(r[0])}" class="${cls(r)}">${r.map((v, i) => `<td class="${esc(columns[i])}">${esc(v)}</td>`).join('')}</tr>`).join('')}</table>`;
const TABLE = `table{border-collapse:collapse;width:100%;font:26px/1 'JetBrains Mono','DejaVu Sans Mono',monospace}
  th{text-align:left;color:#8b949e;font-weight:600;font-size:22px;padding:8px 12px 16px;border-bottom:2px solid #2f3947}
  td{padding:22px 12px;border-bottom:1px solid #1c2330;white-space:nowrap}
  td.price{transition:background .3s,color .3s;border-radius:6px}td.price.on{background:rgba(63,185,80,.25);color:#7ee787;font-weight:700}`;

const label = (price) => `<div class="label"><span>Trail tent</span><strong>$${esc(price)}</strong></div>`;
const LABEL = `.label{background:#f6f1e4;color:#1c1c1c;border-radius:8px;padding:16px 14px;text-align:center;font-family:Inter,'Segoe UI',system-ui,sans-serif}
  .label span{display:block;font-size:24px;font-weight:600}.label strong{display:block;font-size:48px;font-weight:800;line-height:1.15}.bad .label strong{color:#d1242f}.good .label strong{color:#1a7f37}`;

// SQL Server's products, the Redis copy, and the label printed from it.
// window.price() lights the tent's price, window.printed() shows the label.
export const openPage = ({columns, rows, copied}) => panesPage({title: 'Shop', grid: '300px 1fr/510px 1fr', size: 22,
  panes: [{id: 'sql', name: 'dbo.products', sub: 'SQL Server'}, {id: 'copy', name: 'redis-cli', sub: "on the printer's Redis server"}, {id: 'printer', name: 'Label printer', sub: "Sam's"}],
  extra: {sql: table(columns, rows), printer: `<div class="bad">${label(copied)}</div>`},
  css: `${TABLE}${LABEL} main{padding:50px 14px}#sql{grid-row:1/3}table{font-size:24px}td{padding:36px 12px}#sql .body{padding:24px 18px}#copy .body{padding:26px 14px;line-height:1.8}
    #printer .label{width:320px;margin:26px auto 0;box-sizing:border-box;opacity:0;transform:translateY(-24px);transition:opacity .4s,transform .5s}#printer.on .label{opacity:1;transform:none}`})
  .replace('</body>', `<script>window.price = () => document.querySelector('tr[data-id="1"] td.price').classList.add('on');
  window.printed = () => document.getElementById('printer').classList.add('on');</script></body>`);

// How a label gets its price. Above, the copy job and the Redis server it
// fills; below, BifrostQL. window.bifrost() brings BifrostQL in,
// window.address() moves the printer's Redis address to it, window.gone(id)
// strikes a box out, window.label(price) prints the price just read.
export function pathPage({live, copied, from, to}) {
  const box = (id, name, sub, body = '') => `<div class="box" id="${id}"><h2>${name}</h2><p>${sub}</p>${body}</div>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  .box{position:absolute;box-sizing:border-box;border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:22px 20px;transition:opacity .4s,border-color .4s,transform .4s}
  .box h2{margin:0;font-size:28px}.box p{margin:4px 0 0;color:#9aa4b0;font-size:22px}
  .box>strong{display:block;margin-top:22px;font-size:44px;font-weight:800;line-height:1.1}
  #sql,#printer{top:36px;height:590px;width:272px}#sql{left:24px}#printer{right:24px}#sql>strong{margin-top:150px}#sql small{font-size:22px;color:#9aa4b0}
  #job,#redis{top:36px;height:230px;width:240px}#job{left:362px}#redis{left:678px}#redis>strong{color:#ff7b72}
  #bifrost{top:376px;height:250px;left:362px;width:556px;border-color:#58a6ff;opacity:0;transform:translateY(20px)}#bifrost.on{opacity:1;transform:none}
  #bifrost>strong{font:600 32px 'JetBrains Mono','DejaVu Sans Mono',monospace;margin-top:34px;color:#79c0ff}
  .arrow{position:absolute;width:66px;text-align:center;font-size:40px;line-height:1;color:#58a6ff;transition:opacity .4s}.arrow.up{top:131px}.arrow.low{top:481px;opacity:0}
  .low.on{opacity:1}.up.off{opacity:0}
  ${LABEL} #printer .label{margin-top:34px;padding:16px 6px}.addr{margin-top:60px;color:#9aa4b0}.addr b{display:block;margin-top:6px;font:600 23px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#e6edf3}
  .addr b.new{color:#79c0ff;opacity:0;transition:opacity .4s}.moved .addr b.new{opacity:1}.moved .addr b.old{text-decoration:line-through;color:#8b949e}
  #printer.good{border-color:#3fb950}.box.gone{opacity:.3;border-style:dashed;transform:translateY(8px)}.box.gone h2{text-decoration:line-through;text-decoration-thickness:3px}
  </style></head><body>
  ${box('sql', 'SQL Server', "the shop's database", `<strong>${esc(live)}</strong><small>products, row 1</small>`)}
  <div class="arrow up copy" style="left:296px">→</div>${box('job', 'Copy job', 'fills Redis')}
  <div class="arrow up copy" style="left:607px">→</div>${box('redis', 'Redis server', 'the copy', `<strong>${esc(copied)}</strong>`)}
  <div class="arrow up" id="old" style="left:918px">→</div>
  <div class="arrow low" style="left:296px">→</div>${box('bifrost', 'BifrostQL', 'answers Redis from your tables', '<strong>GET products:1</strong>')}<div class="arrow low" id="new" style="left:918px">→</div>
  <div class="box bad" id="printer"><h2>Label printer</h2><p>a Redis client</p>${label(copied)}<div class="addr">Redis address<b class="old">${esc(from)}</b><b class="new">${esc(to)}</b><b class="new">user west</b></div></div>
  <script>
  const $ = (id) => document.getElementById(id);
  window.bifrost = () => { $('bifrost').classList.add('on'); document.querySelector('.low').classList.add('on'); };
  window.address = () => { $('printer').classList.add('moved'); $('old').classList.add('off'); $('new').classList.add('on'); };
  window.gone = (id) => { $(id).classList.add('gone'); document.querySelectorAll('.copy').forEach((e) => e.classList.add('off')); };
  window.label = (price) => { $('printer').querySelector('.label strong').textContent = '$' + price; $('printer').classList.remove('bad'); $('printer').classList.add('good'); };
  </script></body></html>`;
}

// Program.cs's Redis lines and the settings this film is about.
export const setupPage = () => panesPage({title: 'Shop', grid: '343px 1fr/1fr', size: 19, css: '#program .body,#settings .body{padding:10px 12px}',
  panes: [{id: 'program', name: 'Program.cs', sub: 'the BifrostQL host'}, {id: 'settings', name: 'appsettings.json', sub: 'the same host'}]});

// redis-cli above, SQL Server below.
export const pricePage = () => panesPage({title: 'Shop', grid: '1fr 220px/1fr', size: 30,
  panes: [{id: 'cli', name: 'redis-cli', sub: 'signed in as west'}, {id: 'sql', name: 'SQL Server', sub: 'sqlcmd'}]});

// Orders 1 to 3 as SQL Server holds them, and two redis-cli sessions.
// window.order(id) lights a row, window.region(name) a region's rows;
// window.rule() shows the metadata line, window.login() the login's own region.
export const ordersPage = ({columns, rows, rule, login}) => panesPage({title: 'Shop', grid: '210px 1fr 1fr/1fr', size: 20,
  panes: [{id: 'orders', name: 'dbo.orders', sub: 'SQL Server'}, {id: 'west', name: 'redis-cli', sub: 'signed in as west'}, {id: 'east', name: 'redis-cli', sub: ''}],
  extra: {orders: `${table(columns, rows, (r) => r[columns.indexOf('region')])}<div class="rule"><span>appsettings.json</span>${esc(rule)}<em>${esc(login)}</em></div>`},
  css: `${TABLE} table{width:520px;font-size:24px}th{padding:2px 12px 8px}td{padding:5px 12px}tr{transition:background .3s}tr.on{background:rgba(255,166,87,.2)}
    .west td.region{color:#79c0ff}.east td.region{color:#ffa657}#orders .body{position:relative;padding:8px 14px}
    .rule{position:absolute;left:580px;right:20px;top:18px;border:2px solid #3fb950;border-radius:10px;background:rgba(63,185,80,.14);padding:10px 20px 14px;font-size:25px;color:#7ee787;white-space:nowrap;opacity:0;transition:opacity .4s}
    .rule.on{opacity:1}.rule em{display:block;margin-top:8px;font-style:normal;color:#79c0ff;opacity:0;transition:opacity .4s}.rule.login em{opacity:1}.rule span{display:block;color:#9aa4b0;font:600 22px Inter,'Segoe UI',system-ui,sans-serif}`})
  .replace('</body>', `<script>window.order = (id) => document.querySelectorAll('tr').forEach((r) => r.classList.toggle('on', r.dataset.id === String(id)));
  window.region = (name) => document.querySelectorAll('tr').forEach((r) => r.classList.toggle('on', r.classList.contains(name)));
  window.login = (who) => { const r = document.querySelector('.rule'), e = r.querySelector('em'); if (who) e.textContent = e.textContent.replace(/west|east/g, who); r.classList.add('login'); };
  window.rule = () => document.querySelector('.rule').classList.add('on');</script></body>`);

export const limitsPage = () => panesPage({title: 'Shop', grid: '1fr/1fr', size: 27, css: 'main{padding:60px 14px}.body{padding:26px 18px;line-height:1.55}',
  panes: [{id: 'cli', name: 'redis-cli', sub: 'signed in as west'}]});
