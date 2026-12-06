// A request console in large type: one request (a GraphQL document or a SQL
// query), a Run button, and the real response. It stands in for a GraphQL IDE
// or sqlcmd at a size a 1080p film can read, and it never makes anything up:
// Run posts the request to a stage action (`/__stage/<action>`), which sends it
// to the real server, and the page prints what came back.
//
//   stage.routes['/console'] = async () => ({body: consolePage()});
//
// A take sets the request, then clicks Run on camera (clicking it again is a
// real re-run of the same request, not a reload):
//
//   await frame.evaluate((c) => window.consoleSet(c), {
//     title: 'GraphQL', endpoint: 'POST 127.0.0.1:5322/graphql', action: 'graphql-ui',
//     request: '{ tblStock(...) { data { qtyOnHand } } }',   // shown as typed, sent as {query}
//     hero: {path: 'data.tblStock.data.0.qtyOnHand', label: 'qtyOnHand'},
//   });
//   await d.click(frame.getByRole('button', {name: 'Run'}));
//   await frame.waitForFunction(() => window.consoleRuns === 1);
//
// SQL: `action: 'sql-rows'`, `request` is the SQL text, the action answers
// {columns, rows}, and the page prints a table; `hero: {column: 'DeletedDt'}`
// lifts one cell of the first row into the readout. A GraphQL answer with
// errors prints them in red and the readout shows the first message.
// `window.consoleLast` is the last parsed answer, for the take to assert on.

export function consolePage({title = 'Console'} = {}) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${title}</title><style>
  :root{--bg:#0d1117;--panel:#161b22;--line:#2a313c;--ink:#e6edf3;--mut:#8b949e;--key:#79c0ff;--str:#a5d6ff;--num:#ffa657;--ok:#3fb950;--bad:#ff7b72}
  *{box-sizing:border-box}
  body{margin:0;height:100vh;display:flex;flex-direction:column;background:var(--bg);color:var(--ink);font:15px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;align-items:center;gap:12px;padding:12px 18px;background:var(--panel);border-bottom:1px solid var(--line)}
  header b{font-weight:800;font-size:17px;letter-spacing:-.01em}
  header code{font:600 14px 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;color:var(--mut);white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
  header button{margin-left:auto;flex:none;border:0;border-radius:8px;background:#238636;color:#fff;font:700 15px inherit;padding:8px 16px;cursor:pointer}
  header button:disabled{opacity:.6}
  pre{margin:0;font:19px/1.45 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;white-space:pre-wrap;word-break:break-word}
  .req{padding:14px 18px;border-bottom:1px solid var(--line);color:#d2a8ff}
  .res{flex:1;overflow:hidden;padding:14px 18px}
  .res .k{color:var(--key)}.res .s{color:var(--str)}.res .n{color:var(--num)}.res .e{color:var(--bad)}
  .res .hit{background:rgba(63,185,80,.18);outline:2px solid var(--ok);border-radius:4px}
  table{border-collapse:collapse;font:18px 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace}
  th{color:var(--mut);text-align:left;font-weight:600;padding:4px 18px 4px 0;border-bottom:1px solid var(--line)}
  td{padding:6px 18px 6px 0}td.hit{color:var(--ok);font-weight:700}
  .hero{display:none;align-items:baseline;gap:16px;padding:16px 18px 20px;border-top:1px solid var(--line);background:var(--panel)}
  .hero.on{display:flex}
  .hero span{font:600 18px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut)}
  .hero strong{font:800 54px/1 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--ok);font-variant-numeric:tabular-nums}
  .hero.bad strong{color:var(--bad);font-size:30px;line-height:1.2}
  .hero.flash strong{animation:f .9s ease-out}@keyframes f{from{background:rgba(63,185,80,.35)}to{background:transparent}}
  .hero.bad.flash strong{animation-name:fb}@keyframes fb{from{background:rgba(255,123,114,.3)}to{background:transparent}}
  .idle{color:var(--mut)}
</style></head><body>
<header><b id="title">${title}</b><code id="endpoint"></code><button id="run" type="button">Run ▶</button></header>
<pre class="req" id="req"></pre>
<div class="res" id="res"><pre class="idle">Press Run.</pre></div>
<div class="hero" id="hero" data-testid="hero"><span id="heroLabel"></span><strong id="heroValue"></strong></div>
<script>
  let cfg = null;
  window.consoleRuns = 0;
  const $ = (id) => document.getElementById(id);
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const at = (o, p) => p.split('.').reduce((v, k) => (v == null ? v : v[k]), o);
  window.consoleSet = (c) => {
    cfg = c;
    $('title').textContent = c.title; $('endpoint').textContent = c.endpoint; $('req').textContent = c.request;
    $('res').innerHTML = '<pre class="idle">Press Run.</pre>'; $('hero').className = 'hero';
  };
  // Pretty JSON with the hero's value marked: the value itself, not its line.
  function json(v, hitPath, path = '', ind = '') {
    const pad = ind + '  ';
    if (Array.isArray(v)) return v.length ? '[\\n' + v.map((x, i) => pad + json(x, hitPath, path ? path + '.' + i : String(i), pad)).join(',\\n') + '\\n' + ind + ']' : '[]';
    if (v && typeof v === 'object') return '{\\n' + Object.entries(v).map(([k, x]) => pad + '<span class="k">"' + esc(k) + '"</span>: ' + json(x, hitPath, path ? path + '.' + k : k, pad)).join(',\\n') + '\\n' + ind + '}';
    const cls = typeof v === 'number' ? 'n' : 's';
    const s = '<span class="' + cls + '">' + esc(JSON.stringify(v)) + '</span>';
    return path === hitPath ? '<span class="hit">' + s + '</span>' : s;
  }
  async function run() {
    if (!cfg) return;
    $('run').disabled = true;
    try {
      const body = cfg.action.startsWith('sql') ? {sql: cfg.request} : {query: cfg.request};
      const r = await fetch('/__stage/' + cfg.action, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
      const a = await r.json();
      window.consoleLast = a;
      const hero = $('hero'); let value = null; let bad = false;
      if (a.columns) {
        const hc = cfg.hero && cfg.hero.column;
        $('res').innerHTML = '<table><tr>' + a.columns.map((c) => '<th>' + esc(c) + '</th>').join('') + '</tr>'
          + a.rows.map((row, i) => '<tr>' + a.columns.map((c) => '<td class="' + (i === 0 && c === hc ? 'hit' : '') + '">' + esc(row[c] ?? 'NULL') + '</td>').join('') + '</tr>').join('')
          + '</table>' + '<pre class="idle">(' + a.rows.length + ' row' + (a.rows.length === 1 ? '' : 's') + ')</pre>';
        if (hc && a.rows[0]) value = a.rows[0][hc];
      } else if (a.errors && a.errors.length) {
        $('res').innerHTML = '<pre>' + json({errors: a.errors.map((e) => ({message: e.message}))}, '') + '</pre>';
        $('res').querySelectorAll('.s').forEach((s) => s.classList.add('e'));
        value = a.errors[0].message; bad = true;
      } else {
        const hp = cfg.hero && cfg.hero.path;
        $('res').innerHTML = '<pre>' + json(a, hp) + '</pre>';
        if (hp) value = at(a, hp);
      }
      if (cfg.hero && value != null) {
        $('heroLabel').textContent = bad ? 'error' : (cfg.hero.label || cfg.hero.column || '');
        $('heroValue').textContent = String(value);
        hero.className = 'hero on' + (bad ? ' bad' : '');
        void hero.offsetWidth; hero.classList.add('flash');
      }
      window.consoleRuns++;
    } finally { $('run').disabled = false; }
  }
  $('run').addEventListener('click', run);
</script></body></html>`;
}

// A file in large type, read from disk when the page loads, so what the film
// shows is the file as it is. Lines are [{n, text}] (n: the line number shown,
// or null) or {gap: true} for an elision. A line whose text holds one of
// `mark` gets data-mark="<i>"; window.mark(i) highlights it on camera (and
// window.mark() clears), so no tag has to cover the code next to it.
// `footer` is a command line shown above the file (the command that runs on
// it, with its real output); `size` is the code's font size in px.
export function codePage(title, file, lines, {mark = [], color = (h) => h, footer = '', size = 19} = {}) {
  const gutter = lines.some((l) => l.n != null);
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const body = lines.map((l) => {
    if (l.gap) return '<div class="l gap"><i></i>⋯</div>';
    const i = mark.findIndex((m) => l.text.includes(m));
    return `<div class="l"${i >= 0 ? ` data-mark="${i}"` : ''}><i>${l.n ?? ''}</i>${color(esc(l.text)) || ' '}</div>`;
  }).join('');
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
  body{margin:0;background:#0d1117;color:#e6edf3;font:15px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;gap:12px;align-items:baseline;padding:12px 18px;background:#161b22;border-bottom:1px solid #2a313c}
  header b{font-weight:800;font-size:17px}header span{color:#8b949e;font:600 14px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  main{padding:14px 18px;font:${size}px/1.55 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;white-space:pre}
  .run{padding:10px 18px;background:#010409;border-bottom:1px solid #2a313c;font:600 ${size}px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#3fb950;white-space:pre-wrap}
  .l{border-left:4px solid transparent;padding-left:8px;transition:background .3s,border-color .3s}
  .l i{display:${gutter ? 'inline-block' : 'none'};width:2.6em;color:#484f58;font-style:normal}.l.gap{color:#484f58}
  .l.on{background:rgba(63,185,80,.16);border-left-color:#3fb950}
  .k{color:#79c0ff}.s{color:#a5d6ff}.f{color:#d2a8ff}
</style></head><body><header><b>${esc(title)}</b><span>${esc(file)}</span></header>${footer ? `<div class="run" data-testid="run-line">${esc(footer)}</div>` : ''}<main>${body}</main>
<script>window.mark = (i) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', l.dataset.mark === String(i)));</script>
</body></html>`;
}

// A JSON settings section (e.g. a host's BifrostQL:Metadata) on a code page,
// keys and strings coloured.
export function settingsPage(title, file, json, {mark = [], footer = '', size = 19} = {}) {
  const str = '("(?:[^"\\\\]|\\\\.)*")';
  const color = (h) => h
    .replace(new RegExp(`^(\\s*)${str}:`), '$1<span class="k">$2</span>:')
    .replace(new RegExp(`: ${str}(,?)$`), ': <span class="s">$1</span>$2')
    .replace(new RegExp(`^(\\s*)${str}(,?)$`), '$1<span class="s">$2</span>$3');
  const lines = JSON.stringify(json, null, 2).split('\n').map((text) => ({n: null, text}));
  return codePage(title, file, lines, {mark: mark.map((m) => JSON.stringify(m)), color, footer, size});
}

// Chosen line ranges of a source file ([[from, to], ...], 1-based, inclusive)
// with their real line numbers and an elision between ranges.
export function sourcePage(title, file, text, ranges, {mark = []} = {}) {
  const all = text.split('\n');
  const lines = [];
  ranges.forEach(([a, b], k) => {
    if (k) lines.push({gap: true});
    for (let n = a; n <= b; n++) lines.push({n, text: all[n - 1]});
  });
  const color = (h) => h.replace(/\b(use\w+|build\w+Mutation)\b/g, '<span class="f">$1</span>').replace(/(&#39;|')([^']*)'/g, '<span class="s">\'$2\'</span>');
  return codePage(title, file, lines, {mark, color});
}
