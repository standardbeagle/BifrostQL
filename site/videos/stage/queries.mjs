// What SQL Server ran for one request, by its own statistics: the counter, and
// the page that shows it.

// Runs `send()` on an empty plan cache, then asks SQL Server what it ran: each
// statement of a batch that reads `table` (any [dbo] table when it is left
// out), with the table the statement reads from, how often it ran and the rows
// it returned last. `trips` is how often the batches went over the wire: a
// batch's statements travel together. `title` and `limit` name the request on
// the page. SQL Server only.
export async function countQueries(db, {title, limit, table}, send) {
  db.sql('ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;\nGO\n');
  await send();
  const ran = db.sql(`SET NOCOUNT ON;
SELECT CONVERT(varchar(100), s.sql_handle, 1), s.execution_count, s.last_rows, s.last_elapsed_time,
  LEFT(SUBSTRING(q.tail, 1, 200), NULLIF(CHARINDEX(']', q.tail), 0) - 1), REPLACE(REPLACE(LEFT(q.text, 200), CHAR(10), ' '), CHAR(13), ' ')
FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) a
CROSS APPLY (SELECT SUBSTRING(t.text, s.statement_start_offset / 2 + 1, (IIF(s.statement_end_offset = -1, DATALENGTH(t.text), s.statement_end_offset) - s.statement_start_offset) / 2 + 1)) p(text)
CROSS APPLY (SELECT p.text, RIGHT(p.text, NULLIF(CHARINDEX(REVERSE('[dbo].['), REVERSE(p.text)), 0) - 1)) q(text, tail) -- from the last table it names, the one it reads
WHERE a.attribute = 'dbid' AND a.value = DB_ID() AND t.text LIKE '%${table ? `[[]${table}]` : '[[]dbo].[[]'}%' AND t.text NOT LIKE '%dm_exec_query_stats%'
ORDER BY s.sql_handle, s.statement_start_offset;
GO
`).split('\n').filter((l) => l.startsWith('0x')).map((l) => {
    const [batch, times, rows, us, table, sql] = l.split('\t');
    return {batch, times: Number(times), rows: Number(rows), us: Number(us), sql, table};
  });
  const perBatch = new Map();
  for (const q of ran) perBatch.set(q.batch, Math.max(perBatch.get(q.batch) || 0, q.times));
  const run = {title, limit, batches: perBatch.size, trips: [...perBatch.values()].reduce((a, b) => a + b, 0), times: ran.map((q) => q.times), tables: ran.map((q) => q.table), us: ran.map((q) => q.us),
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

// Two ways to fill one page, by the trips each makes to the database: a square
// per query, grouped by table, and the trips as a number. Queries that travel
// together share a frame. `sides` are [{name, sub, run}] with countQueries
// runs; window.show(side) fills that side in, and window.counted says when its
// squares are all there. The numbers count up with the squares. `why`, lines of
// text, stands where the second side goes until that side is shown.
const HUE = {orders: '#58a6ff', customers: '#d2a8ff', order_items: '#ffa657', products: '#7ee787'};
export function tripsPage(sides, {why = []} = {}) {
  const side = ({name, sub, run}, k) => {
    const together = run.trips === 1;
    const rows = run.tables.map((table, i) => `<div class="t"><span style="color:${HUE[table]}">${table}</span><b>${n(run.times[i])}</b>
      <div class="sq">${`<i style="background:${HUE[table]}"></i>`.repeat(run.times[i])}</div></div>`).join('');
    return `<section id="s${k}"><h1>${name}</h1><p>${sub}</p><div class="rows${together ? ' together' : ''}">${rows}</div>
      <div class="sum ${together ? 'ok' : 'bad'}"><strong>${n(run.trips)}</strong><span>${together ? 'trip' : 'trips'} to the database<br>${n(run.times.reduce((a, b) => a + b, 0))} queries</span></div></section>`;
  };
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>trips</title><style>
  *{box-sizing:border-box}html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  body{display:grid;grid-template-columns:repeat(${sides.length},1fr)}
  section{display:flex;flex-direction:column;padding:20px 30px 18px;min-width:0;opacity:0;transition:opacity .35s}section.on{opacity:1}section+section{border-left:2px solid #2a313c}
  h1{margin:0;font-size:32px}p{margin:2px 0 8px;color:#9aa4b0;font-weight:600}
  .rows{flex:1;display:flex;flex-direction:column;gap:9px;padding:12px 18px;align-self:stretch;border:3px solid transparent;border-radius:14px}
  .rows.together{flex:none;border-color:#3fb950}
  .t{display:grid;grid-template-columns:1fr auto;align-items:baseline}.t span{font:700 25px 'JetBrains Mono','DejaVu Sans Mono',monospace}.t b{font:800 31px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  .sq{grid-column:1/-1;display:flex;flex-wrap:wrap;gap:3px;margin-top:4px}.sq i{width:12px;height:12px;border-radius:3px;opacity:0}.sq i.on{opacity:1}
  .sum{display:flex;align-items:center;gap:20px;margin-top:auto;padding-top:14px;opacity:0;transition:opacity .3s}.sum.on{opacity:1}
  .sum strong{font:800 92px/1 'JetBrains Mono','DejaVu Sans Mono',monospace}.bad strong{color:#ff7b72}.ok strong{color:#3fb950}.sum span{font-weight:700;font-size:25px}
  #why{position:fixed;left:50%;right:0;top:110px;padding:0 44px;font-size:30px;font-weight:700;line-height:1.5;transition:opacity .2s}#why p{color:#e6edf3;font-weight:700;margin:0 0 22px}
  aside{position:fixed;right:30px;bottom:18px;color:#9aa4b0;font-size:19px;font-weight:600}
</style></head><body>${sides.map(side).join('')}${why.length ? `<div id="why">${why.map((w) => `<p>${w}</p>`).join('')}</div>` : ''}<aside>Counted by SQL Server</aside>
<script>window.counted = [];
window.show = (k, ms = 1400) => { const s = document.getElementById('s' + k); s.classList.add('on'); if (k === 1) document.getElementById('why')?.remove();
  const nums = [...s.querySelectorAll('b')];
  const all = [...s.querySelectorAll('i')], t0 = performance.now();
  const step = (t) => { const upTo = Math.ceil(all.length * Math.min(1, (t - t0) / ms)); all.slice(0, upTo).forEach((e) => e.classList.add('on'));
    nums.forEach((b) => { b.textContent = b.parentNode.querySelectorAll('i.on').length.toLocaleString('en-US'); });
    if (upTo < all.length) requestAnimationFrame(step); else { s.querySelector('.sum').classList.add('on'); window.counted[k] = true; } };
  requestAnimationFrame(step); };</script></body></html>`;
}
