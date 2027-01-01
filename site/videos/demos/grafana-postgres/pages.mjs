// The film's own page: SQL Server's orders, read when the page loads.
import {escapeHtml as esc} from '../../stage/html.mjs';

const CSS = `
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{padding:14px 30px;background:#161b22;border-bottom:1px solid #2a313c;color:#8b949e;font-weight:600;font-size:18px}
  header b{color:#e6edf3;font-size:22px;margin-right:12px}
  main{padding:26px 34px;box-sizing:border-box}
  table{border-collapse:collapse;width:100%;font:25px/1 'JetBrains Mono','DejaVu Sans Mono',monospace}
  th{text-align:left;color:#8b949e;font-weight:600;font-size:21px;padding:0 18px 14px;border-bottom:2px solid #2f3947}
  td{padding:19px 18px;border-bottom:1px solid #1c2330;white-space:nowrap}
  .west td.region{color:#79c0ff}.east td.region{color:#ffa657}
  tr{transition:background .4s}tr.on{background:rgba(88,166,255,.13)}tr.on.east{background:rgba(255,166,87,.15)}
  .num{text-align:right}`;
const page = (title, sub, css, body, script = '') => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body><header><b>${esc(title)}</b>${esc(sub)}</header><main>${body}</main><script>${script}</script></body></html>`;

// SQL Server's orders table: {columns, rows}. window.lit(region) lights one region's rows.
export function tablePage({columns, rows}) {
  const region = columns.indexOf('region');
  const num = new Set(['total']);
  return page('dbo.orders', 'SQL Server', '', `<table><tr>${columns.map((c) => `<th class="${num.has(c) ? 'num' : ''}">${esc(c)}</th>`).join('')}</tr>
    ${rows.map((r) => `<tr class="${esc(r[region])}">${r.map((v, i) => `<td class="${esc(columns[i])}${num.has(columns[i]) ? ' num' : ''}">${esc(v)}</td>`).join('')}</tr>`).join('')}</table>`,
  `window.lit = (region) => document.querySelectorAll('tr').forEach((tr) => tr.classList.toggle('on', !!region && tr.classList.contains(region)));`);
}
