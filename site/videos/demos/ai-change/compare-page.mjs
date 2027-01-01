// SQL Server's own rows before the conversation and now, side by side, with
// what differs marked. window.now() shows the right half; window.own(region) marks
// that region's rows, the ones its person has in the app.
import {escapeHtml} from '../../stage/html.mjs';

export const changed = (before, now) => now.filter((r, i) => r.status !== before[i].status).map((r) => r.id);

export function comparePage(sql, before, now) {
  const marks = changed(before, now);
  const table = (rows, title, cls) => `<section class="${cls}"><h2>${title}</h2><table><tr>${Object.keys(rows[0]).map((c) => `<th>${c}</th>`).join('')}</tr>${rows.map((r) =>
    `<tr data-region="${escapeHtml(r.region)}" class="${cls === 'now' && marks.includes(r.id) ? 'hit' : ''}">${Object.entries(r).map(([c, v]) => `<td>${c === 'status' ? `<i class="${escapeHtml(v)}">${escapeHtml(v)}</i>` : escapeHtml(v)}</td>`).join('')}</tr>`).join('')}</table></section>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>SQL Server</title><style>
  html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;overflow:hidden;font:24px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{padding:14px 30px;background:#161b22;border-bottom:1px solid #2a313c;font-weight:800;font-size:22px}header code{display:block;margin-top:6px;font:600 21px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#d2a8ff}
  main{display:grid;grid-template-columns:1fr 1fr;gap:40px;padding:26px 30px}h2{margin:0 0 12px;font-size:24px;color:#9aa4b0}
  table{width:100%;border-collapse:collapse;font:600 25px 'JetBrains Mono','DejaVu Sans Mono',monospace}td,th{text-align:left;padding:13px 14px;border-bottom:1px solid #2a313c}th{color:#9aa4b0;font-size:21px}
  i{font-style:normal;border:2px solid #3fb950;color:#3fb950;border-radius:999px;padding:1px 14px}i.open{border-color:#d29922;color:#e3b341}
  .now{opacity:0;transition:opacity .4s}.now.on{opacity:1}.now.on .hit{animation:hit .4s .7s forwards}@keyframes hit{to{background:#12361f;box-shadow:inset 6px 0 0 #3fb950}}
  tr td:nth-child(2){transition:color .4s}tr.own td:nth-child(2){color:#e3b341;text-decoration:underline;text-underline-offset:6px}
</style></head><body><header>SQL Server · Shop<code>${escapeHtml(sql)}</code></header><main>${table(before, 'Before the chat', 'before')}${table(now, 'Now', 'now')}</main>
<script>window.own = (region) => document.querySelectorAll('tr[data-region]').forEach((r) => r.classList.toggle('own', r.dataset.region === region));
window.now = () => document.querySelector('.now').classList.add('on');</script></body></html>`;
}
