// The bug hunt's ledger as a page: every finding the hunt logged against
// bifrostui at the before build (db/findings.json: id, severity, kind and
// title as the hunt wrote them; `fix`, every commit in `git log <before>..<after>`
// that names the finding, and `tests`, the test files those commits touch),
// one card each.
//
//   window.board.pick(ids)    lift these cards, dim the rest
//   window.board.fix(ms)      turn every card to "<commit> +n · k tests", in order
//   window.board.counts       {total, p1, p2, p3, fixed, tested}
import {escapeHtml} from '../../stage/html.mjs';

export function boardPage(findings, {build}) {
  const count = (s) => findings.filter((f) => f.sev === s).length;
  const cards = findings.map((f) => `<div class="card ${f.sev.toLowerCase()}" data-id="${f.id}" data-fix="${escapeHtml(f.fix.length ? f.fix[0] + (f.fix.length > 1 ? ` +${f.fix.length - 1}` : '') : '')}" data-tests="${f.tests || 0}">
  <div class="top"><b>${f.id}</b><span class="sev">${f.sev}</span><span class="kind">${escapeHtml(f.kind)}</span><span class="fixed"></span></div>
  <div class="t">${escapeHtml(f.title)}</div></div>`).join('\n');
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Bug hunt</title><style>
  :root{--bg:#0d1117;--panel:#161b22;--line:#2a313c;--ink:#e6edf3;--mut:#8b949e;--p1:#ff7b72;--p2:#e3b341;--p3:#79c0ff;--ok:#3fb950}
  *{box-sizing:border-box}
  body{margin:0;height:100vh;background:var(--bg);color:var(--ink);font:13px/1.3 Inter,'Segoe UI',system-ui,sans-serif;display:flex;flex-direction:column}
  header{display:flex;align-items:baseline;gap:18px;padding:14px 20px 10px}
  header h1{margin:0;font-size:24px;font-weight:800;letter-spacing:-.01em}
  header code{font:600 14px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut)}
  .counts{margin-left:auto;display:flex;gap:14px;font:700 15px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  .counts .p1{color:var(--p1)}.counts .p2{color:var(--p2)}.counts .p3{color:var(--p3)}.counts .ok{color:var(--ok)}
  .grid{flex:1;display:grid;grid-template-columns:repeat(5,1fr);grid-auto-rows:1fr;gap:6px;padding:4px 20px 16px}
  .card{background:var(--panel);border:1px solid var(--line);border-left:4px solid var(--p3);border-radius:6px;padding:5px 8px;overflow:hidden;transition:opacity .4s,transform .4s,border-color .3s,background .3s}
  .card.p1{border-left-color:var(--p1)}.card.p2{border-left-color:var(--p2)}
  .top{display:flex;gap:7px;align-items:center;font:700 12px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  .sev{color:var(--mut)}.card.p1 .sev{color:var(--p1)}.card.p2 .sev{color:var(--p2)}
  .kind{color:var(--mut);font-weight:500}
  .fixed{margin-left:auto;color:var(--ok);font-weight:800}
  .t{white-space:nowrap;overflow:hidden;text-overflow:ellipsis;color:#c9d1d9;margin-top:2px}
  body.picking .card{opacity:.25}
  body.picking .card.on{opacity:1;transform:scale(1.04);border-color:#e6edf3;background:#1f2630}
  .card.done{border-left-color:var(--ok);background:#13251a}
  .card.done .kind{display:none}.fixed{font-size:11px;white-space:nowrap}
  </style></head><body>
<header><h1>Bug hunt</h1><code>bifrostui @ ${escapeHtml(build)}</code>
<div class="counts"><span id="total">${findings.length} found</span><span class="p1">${count('P1')} P1</span><span class="p2">${count('P2')} P2</span><span class="p3">${count('P3')} P3</span><span class="ok" id="fixed"></span></div></header>
<div class="grid" id="grid">${cards}</div>
<script>
  const all = () => [...document.querySelectorAll('.card')];
  window.board = {
    counts: {total: ${findings.length}, p1: ${count('P1')}, p2: ${count('P2')}, p3: ${count('P3')}, fixed: 0, tested: 0},
    pick(ids) {
      document.body.classList.toggle('picking', !!(ids && ids.length));
      all().forEach((c) => c.classList.toggle('on', !!ids && ids.includes(c.dataset.id)));
    },
    async fix(ms = 1600) {
      this.pick(null);
      const cs = all();
      const step = ms / cs.length;
      for (const c of cs) {
        if (!c.dataset.fix) continue;
        c.classList.add('done');
        const n = Number(c.dataset.tests);
        c.querySelector('.fixed').textContent = c.dataset.fix + ' · ' + n + (n === 1 ? ' test' : ' tests');
        this.counts.fixed++;
        if (n > 0) this.counts.tested++;
        document.getElementById('fixed').textContent = this.counts.fixed + ' fixed · ' + this.counts.tested + ' with tests';
        await new Promise((r) => setTimeout(r, step));
      }
      return this.counts;
    },
  };
</script></body></html>`;
}
