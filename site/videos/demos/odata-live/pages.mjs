// The film's own pages: the copy Mia works from, and where BifrostQL stands.
import {escapeHtml as esc} from '../../stage/html.mjs';

const CSS = `
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:26px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{padding:14px 30px;background:#161b22;border-bottom:1px solid #2a313c;color:#9aa4b0;font-weight:600;font-size:20px}
  header b{color:#e6edf3;font-size:23px;margin-right:12px}
  main{padding:30px 34px;box-sizing:border-box}
  .fade{opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}.fade.on{opacity:1;transform:none}`;
const page = (title, sub, css, body) => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body><header><b>${esc(title)}</b>${esc(sub)}</header><main>${body}</main>
<script>window.reveal = (...ids) => ids.forEach((id) => document.getElementById(id).classList.add('on'));</script></body></html>`;

// The exported copy and the order that is not in it: reveal('late'), then reveal('way').
export function copyPage({columns, rows}) {
  return page("Mia's order list", 'the copy Sam exported', `
    section{border:2px solid #2f3947;border-radius:12px;background:#0d1117;padding:20px 28px;margin-bottom:22px}
    h2{margin:0 0 12px;font-size:30px}table{border-collapse:collapse;width:100%;font:25px/1 'JetBrains Mono','DejaVu Sans Mono',monospace}
    th{text-align:left;color:#9aa4b0;font-size:22px;padding:0 14px 12px}td{padding:13px 14px;border-top:1px solid #1c2330}
    #late{border-color:#d29922}#late h2{margin:0;color:#e3b341}#way{border-color:#3fb950}#way h2{margin:0;color:#7ee787}`,
  `<section id="copy"><h2>Orders, sent Monday</h2><table><tr>${columns.map((c) => `<th>${esc(c)}</th>`).join('')}</tr>
    ${rows.map((r) => `<tr>${r.map((v) => `<td>${esc(v)}</td>`).join('')}</tr>`).join('')}</table></section>
    <section class="fade" id="late"><h2>Tuesday's order: not in the copy</h2></section>
    <section class="fade" id="way"><h2>With BifrostQL: straight from the database</h2></section>`);
}

// Database, BifrostQL, feed, Excel: reveal('db'), 'lib', 'feed', 'excel'.
export function chainPage() {
  return page('BifrostQL', 'a .NET library', `
    main{display:grid;grid-template-columns:1fr auto 1fr auto 1fr;gap:20px;align-items:center;height:520px}
    .box{border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:44px 14px;text-align:center;font-size:36px;font-weight:700}
    .box small{display:block;font-weight:400;font-size:24px;color:#b1bac4;margin-top:10px}
    #lib{border-color:#3fb950}#excel{border-color:#58a6ff}i{font-style:normal;color:#3fb950;font-size:34px;text-align:center}i small{display:block;font-size:24px;font-weight:600}`,
  `<div class="box fade" id="db">SQL Server<small>the database you have</small></div><i class="fade" id="reads">&#8594;</i>
    <div class="box fade" id="lib">BifrostQL<small>in your .NET host</small></div><i class="fade" id="feed"><small>OData</small>&#8594;</i>
    <div class="box fade" id="excel">Excel<small>reads the feed</small></div>`);
}
