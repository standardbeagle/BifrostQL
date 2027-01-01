// What SQL Server ran for one request, by its own statistics: the counter, and
// the page that shows it.

// Runs `send()` on an empty plan cache, then asks SQL Server what it ran: each
// statement of a batch that reads `table`, with the table the statement reads
// from, how often it ran and the rows it returned last. `title` and `limit`
// name the request on the page. SQL Server only.
export async function countQueries(db, {title, limit, table}, send) {
  db.sql('ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;\nGO\n');
  await send();
  const ran = db.sql(`SET NOCOUNT ON;
SELECT CONVERT(varchar(100), s.sql_handle, 1), s.execution_count, s.last_rows, s.last_elapsed_time,
  LEFT(SUBSTRING(q.tail, 1, 200), CHARINDEX(']', q.tail) - 1), REPLACE(REPLACE(LEFT(q.text, 200), CHAR(10), ' '), CHAR(13), ' ')
FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) a
CROSS APPLY (SELECT SUBSTRING(t.text, s.statement_start_offset / 2 + 1, (IIF(s.statement_end_offset = -1, DATALENGTH(t.text), s.statement_end_offset) - s.statement_start_offset) / 2 + 1)) p(text)
CROSS APPLY (SELECT p.text, RIGHT(p.text, CHARINDEX(REVERSE('[dbo].['), REVERSE(p.text)) - 1)) q(text, tail) -- from the last table it names, the one it reads
WHERE a.attribute = 'dbid' AND a.value = DB_ID() AND t.text LIKE '%[[]${table}]%' AND t.text NOT LIKE '%dm_exec_query_stats%'
ORDER BY s.sql_handle, s.statement_start_offset;
GO
`).split('\n').filter((l) => l.startsWith('0x')).map((l) => {
    const [batch, times, rows, us, table, sql] = l.split('\t');
    return {batch, times: Number(times), rows: Number(rows), us: Number(us), sql, table};
  });
  const run = {title, limit, batches: new Set(ran.map((q) => q.batch)).size, times: ran.map((q) => q.times), tables: ran.map((q) => q.table), us: ran.map((q) => q.us),
    rows: Object.fromEntries(ran.map((q) => [q.table, q.rows]))};
  console.log('queries', JSON.stringify(run), JSON.stringify(ran.map((q) => q.sql)));
  return run;
}

// A line per query, with the table it reads and the rows it returned.
// window.runs(i) shows the i-th request's column ({title, limit, rows: {table: n}}).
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
<table><thead><tr><th></th><th></th>${requests.map((r, k) => `<th class="c c${k}">limit: ${r.limit}<b>${r.title}</b></th>`).join('')}</tr></thead>
<tbody>${statements.map(row).join('')}</tbody>
<tfoot><tr><td></td><td class="sql" style="color:#7ee787">sent together, in one round trip</td>${requests.map((r, k) => `<td class="c c${k}">${statements.length} queries</td>`).join('')}</tr></tfoot></table>
<script>window.runs = (i) => document.querySelectorAll('.c' + i).forEach((e) => e.classList.add('on'));</script></body></html>`;
}
