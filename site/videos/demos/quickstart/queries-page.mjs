// What SQL Server ran for one request, by its own statistics: a line per query
// with the table it reads and the rows it returned. window.runs(i) shows the
// i-th request's column ({title, rows: {table: n}}), window.total() the count
// under the columns.
const n = (v) => v.toLocaleString('en-US');

export function queriesPage(statements, requests) {
  const row = (s, i) => `<tr><td class="no">${i + 1}</td><td class="sql">SELECT … <b>${s.table}</b></td>${requests.map((r, k) =>
    `<td class="c c${k}">${n(r.rows[s.table])}</td>`).join('')}</tr>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>queries</title><style>
  html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;overflow:hidden;font:24px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;gap:14px;align-items:baseline;padding:14px 26px;background:#161b22;border-bottom:1px solid #2a313c}
  header b{font-size:24px;font-weight:800}header span{color:#9aa4b0;font-weight:600;font-size:19px}
  table{border-collapse:collapse;width:calc(100% - 80px);margin:24px 40px}
  th{font-size:22px;font-weight:700;color:#9aa4b0;text-align:right;padding:6px 20px}th:nth-child(-n+2){text-align:left}
  th b{display:block;font-size:31px;color:#e6edf3}
  td{border-top:1px solid #2a313c;padding:13px 20px;text-align:right;font:600 29px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  .no{width:40px;text-align:left;color:#58a6ff}.sql{text-align:left;color:#9aa4b0}.sql b{color:#d2a8ff}
  tfoot td{border-top:3px solid #3fb950;font-family:Inter,'Segoe UI',system-ui,sans-serif;font-weight:800;font-size:31px;color:#7ee787;padding-top:18px}
  .c{opacity:0;transition:opacity .45s}.on{opacity:1}
</style></head><body><header><b>SQL Server</b><span>the queries it ran for one request, and the rows each returned</span></header>
<table><thead><tr><th></th><th></th>${requests.map((r, k) => `<th class="c c${k}">rows with<b>${r.title}</b></th>`).join('')}</tr></thead>
<tbody>${statements.map(row).join('')}</tbody>
<tfoot><tr><td></td><td class="sql" style="color:#7ee787">sent together, in one round trip</td>${requests.map((r, k) => `<td class="c c${k}">${statements.length} queries</td>`).join('')}</tr></tfoot></table>
<script>window.runs = (i) => document.querySelectorAll('.c' + i).forEach((e) => e.classList.add('on'));</script></body></html>`;
}
