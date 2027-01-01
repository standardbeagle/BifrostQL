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
// `hero.bad` paints the readout red (a wrong value). `hero.text` shows a fixed word in the readout instead of the value (the
// real answer stays in the response pane). `rows: {path, total}` prints the
// array at `path` of a GraphQL answer as a table (and the number at `total`
// above it) instead of the JSON, so a page of rows fits; `hit` (a column)
// marks that cell of the first row. `prior: {label,
// value, bad}` keeps an earlier outcome in the footer beside this one.
// `rows: [{path, title, tone}, ...]` prints several such lists side by side; `tone:
// {column: css colour}` colours that column's cells.
// `window.consoleLast` is the last parsed answer, for the take to assert on.

import {escapeHtml} from './html.mjs';
export function consolePage({title = 'Console'} = {}) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${title}</title><style>
  :root{--bg:#0d1117;--panel:#161b22;--line:#2a313c;--ink:#e6edf3;--mut:#8b949e;--key:#79c0ff;--str:#a5d6ff;--num:#ffa657;--ok:#3fb950;--bad:#ff7b72}
  *{box-sizing:border-box}
  body{margin:0;height:100vh;display:flex;flex-direction:column;background:var(--bg);color:var(--ink);font:15px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;align-items:center;gap:12px;padding:12px 18px;background:var(--panel);border-bottom:1px solid var(--line)}
  header b{flex:none;white-space:nowrap;font-weight:800;font-size:17px;letter-spacing:-.01em}
  header code{min-width:0;font:600 14px 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;color:var(--mut);white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
  header button{margin-left:auto;flex:none;border:0;border-radius:8px;background:#238636;color:#fff;font:700 15px inherit;padding:8px 16px;cursor:pointer}
  header button:disabled{opacity:.6}
  pre{margin:0;font:19px/1.45 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;white-space:pre-wrap;word-break:break-word}
  .req{padding:14px 18px;border-bottom:1px solid var(--line);color:#d2a8ff}
  .req.reveal{animation:rv 1.2s steps(24,end)}@keyframes rv{from{clip-path:inset(0 0 100% 0)}to{clip-path:inset(0 0 0 0)}}
  .res{flex:1;overflow:hidden;padding:14px 18px}
  .res.over{-webkit-mask-image:linear-gradient(to bottom,#000 calc(100% - var(--fade,36px)),transparent);mask-image:linear-gradient(to bottom,#000 calc(100% - var(--fade,36px)),transparent)}
  .res pre.term{color:var(--ink)}.res pre.term b{color:var(--mut);font-weight:600}
  .res .k{color:var(--key)}.res .s{color:var(--str)}.res .n{color:var(--num)}.res .e{color:var(--bad)}
  .res .hit{background:rgba(63,185,80,.18);outline:2px solid var(--ok);border-radius:4px}
  table{border-collapse:collapse;font:18px 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace}
  th{color:var(--mut);text-align:left;font-weight:600;padding:4px 18px 4px 0;border-bottom:1px solid var(--line)}
  td{padding:6px 18px 6px 0}td.hit{color:var(--ok);font-weight:700}
  body.badhit .res .hit{background:rgba(248,81,73,.16);outline-color:var(--bad)}body.badhit td.hit{color:var(--bad)}
  .hero{display:none;flex-wrap:wrap;min-width:0;align-items:baseline;gap:4px 16px;padding:16px 18px 20px;border-top:1px solid var(--line);background:var(--panel)}
  .hero.on{display:flex}
  .hero span{white-space:nowrap;font:600 18px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut)}
  .hero strong{font:800 72px/1 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--ok);font-variant-numeric:tabular-nums}
  .hero.slow strong{color:#e3b341}
  .hero strong{white-space:nowrap}
  .hero em{display:none;align-self:center;font:800 30px 'JetBrains Mono','DejaVu Sans Mono',monospace;font-style:normal;color:var(--ok);white-space:nowrap;padding:4px 12px;border-radius:999px;background:rgba(63,185,80,.16);border:2px solid var(--ok)}
  .hero em.on{display:inline-block}
  .note{display:none;align-items:baseline;gap:14px;padding:10px 18px;border-top:1px solid var(--line);background:#11161d;font:600 17px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut)}
  .note.on{display:flex}.note code{color:var(--ink)}
  .hero.small strong{font-size:34px;color:var(--ink)}
  .hero.bad strong{color:var(--bad);font-size:34px;line-height:1.2;white-space:normal;min-width:0;overflow-wrap:anywhere}
  .hero.flash strong{animation:f .9s ease-out}@keyframes f{from{background:rgba(63,185,80,.35)}to{background:transparent}}
  .hero.bad.flash strong{animation-name:fb}@keyframes fb{from{background:rgba(255,123,114,.3)}to{background:transparent}}
  .idle{color:var(--mut)}
  .res pre.running{font-size:72px;font-weight:700;text-align:center;padding-top:12%}.res pre.running span{color:var(--ink)}
  .who{display:none;flex:none;align-items:center;gap:10px;padding:6px 16px;border-radius:999px;border:2px solid var(--line);font:700 22px Inter,'Segoe UI',system-ui,sans-serif}
  .who.on{display:flex}.who i{font-style:normal;font-weight:600;color:var(--mut)}
  .foot{display:flex;flex-wrap:wrap;align-items:stretch;border-top:1px solid var(--line);background:var(--panel)}
  .foot .hero{flex:1 1 auto;border-top:0}
  .check{display:none;flex:none;margin-left:auto;flex-direction:column;justify-content:center;gap:4px;padding:12px 28px;border-left:1px solid var(--line)}
  .check.on{display:flex}
  .check span{font:600 16px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut);white-space:nowrap}
  .check strong{font:800 56px/1 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--ink);font-variant-numeric:tabular-nums}
  .check.flash strong{animation:f .9s ease-out;color:var(--ok)}
  .prior{display:none;flex:none;flex-direction:column;justify-content:center;gap:4px;padding:12px 28px;border-right:1px solid var(--line);opacity:.85}
  .prior.on{display:flex}.prior span{font:600 16px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut);white-space:nowrap}
  .prior strong{font:800 30px/1.1 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--ok)}.prior.bad strong{color:var(--bad)}
  .res .total{font:600 18px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut);margin:0 0 10px}.res .total b{color:var(--num)}
  .claims{display:none;align-items:baseline;gap:14px;padding:10px 18px;border-bottom:1px solid var(--line);background:#11161d;font:600 18px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--mut)}
  .res td.tint span{padding:2px 10px;border-radius:999px;border:2px solid currentColor;font-weight:700}
  .lists{display:flex;flex-wrap:wrap;gap:10px 44px}
  .claims.on{display:flex}.claims code{color:var(--ink)}.claims b{color:#e3b341;font-weight:800}
</style></head><body>
<header><b id="title">${title}</b><code id="endpoint"></code><span class="who" id="who" data-testid="who"></span><button id="run" type="button">Run ▶</button></header>
<div class="claims" id="claims" data-testid="claims"></div>
<pre class="req" id="req"></pre>
<div class="res" id="res"><pre class="idle"></pre></div>
<div class="note" id="note" data-testid="note"><span id="noteLabel"></span><code id="noteText"></code></div>
<div class="foot"><div class="prior" id="prior" data-testid="prior"><span id="priorLabel"></span><strong id="priorValue"></strong></div><div class="hero" id="hero" data-testid="hero"><span id="heroLabel"></span><strong id="heroValue"></strong><em id="heroX"></em></div>
<div class="check" id="check" data-testid="check"><span id="checkLabel"></span><strong id="checkValue"></strong></div></div>
<script>
  let cfg = null;
  window.consoleRuns = 0;
  const $ = (id) => document.getElementById(id);
  // Overflow is rendered content (text and boxes, not margins or padding) more than a line's leading past the
  // pane's bottom edge. The fade is at most 36px and at most a quarter of the pane, so a short pane's one
  // line is never faded away.
  const fit = () => {
    const r = $('res'), range = document.createRange();
    range.selectNodeContents(r);
    const box = r.getBoundingClientRect();
    r.style.setProperty('--fade', Math.round(Math.min(36, box.height / 4)) + 'px');
    r.classList.toggle('over', range.getBoundingClientRect().bottom > box.bottom + 4);
  };
  new ResizeObserver(fit).observe($('res'));
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  const at = (o, p) => p.split('.').reduce((v, k) => (v == null ? v : v[k]), o);
  // c.caller = {name, role, claims, keys, key}: a chip naming who the request
  // runs as; claims (the bearer token's decoded payload, as sent) show under
  // the header: the claims named in keys (default sub, name, role), with key
  // (default role) picked out.
  // c.measure = {rows, label}: the page times the Run (request sent to answer
  // read, wall clock in this browser) and the readout shows rows per second;
  // rows is a count or a path into the answer. window.consoleMeasured holds
  // {rows, ms, rate}. measure.unit names what is counted (default rows):
  // 'GETs' reads "N GETs in 1.20 s" and "R GETs/s".
  // c.text: the answer's text field is shown as terminal output (a
  // prompt line, then its reply), not as JSON; the prompt is dimmed.
  // c.check = {sql, column, label}: a real SQL read shown beside the result, run
  // when the console is set and again after every Run; window.consoleCheck holds
  // the value it shows, and consoleSet resolves once the first read is on screen.
  // check.after: no read until the first Run (the strip shows a dash), and
  // {{path}} in check.sql is replaced by that path's value in the Run's answer
  // (a number only), so the strip reads the row the request just wrote.
  // c.compact prints the answer on one line (a short answer under a long
  // request). A hero path into errors (errors.0.extensions.actionIndex)
  // shows that field of an error answer instead of its message.
  // c.hero.small draws the readout at secondary size. measure.slow draws the
  // rate in amber; measure.vs (another rate) adds "N× faster" beside it,
  // computed from the two measured rates.
  // window.consoleNote(label, text) shows a slim strip under the answer (a
  // host log line, as written); consoleSet clears it. An error answer shows
  // each error's message with its extensions code and actionIndex.
  // c.tint = {column, colors: {value: css colour}}: a table column's cells drawn
  // as pills in their value's colour. c.caller.color outlines the caller chip.
  window.consoleSet = async (c) => {
    cfg = c;
    $('title').textContent = c.title; $('endpoint').textContent = c.endpoint; $('req').innerHTML = '<span id="reqText">' + esc(c.request) + '</span>';
    $('res').innerHTML = '<pre class="idle"></pre>'; fit(); $('hero').className = 'hero'; $('heroX').className = ''; $('note').className = 'note';
    const pr = $('prior');
    if (c.prior) { $('priorLabel').textContent = c.prior.label; $('priorValue').textContent = c.prior.value; pr.className = 'prior on' + (c.prior.bad ? ' bad' : ''); }
    else pr.className = 'prior';
    const who = $('who');
    if (c.caller) { who.innerHTML = esc(c.caller.name) + ' <i>' + esc(c.caller.role) + '</i>'; who.className = 'who on'; who.style.borderColor = c.caller.color || ''; who.style.color = c.caller.color || ''; }
    else who.className = 'who';
    const cl = $('claims');
    if (c.caller && c.caller.claims) {
      const keys = c.caller.keys || ['sub', 'name', 'role'], hot = c.caller.key || 'role';
      const shown = Object.fromEntries(keys.filter((k) => k in c.caller.claims).map((k) => [k, c.caller.claims[k]]));
      cl.innerHTML = 'Bearer token claims <code>{ ' + Object.entries(shown).map(([k, v]) => (k === hot ? '<b>' : '')
        + esc(JSON.stringify(k) + ': ' + JSON.stringify(v)) + (k === hot ? '</b>' : '')).join(', ') + ' }</code>';
      cl.className = 'claims on';
    } else cl.className = 'claims';
    if (c.check && c.check.after) { window.consoleCheck = undefined; $('checkLabel').textContent = c.check.label; $('checkValue').textContent = '—'; $('check').className = 'check on'; }
    else if (c.check) await check(false); else { $('check').className = 'check'; window.consoleCheck = undefined; }
  };
  // Read the SQL value (no paint), so a Run can show its answer and the
  // re-read in the same frame: never a result beside a stale SQL value.
  // The request writes itself in, top to bottom (a take that opens on the
  // console needs motion from its first frame).
  window.consoleNote = (label, text) => { $('noteLabel').textContent = label; $('noteText').textContent = text; $('note').className = 'note on'; };
  window.consoleReveal = () => { const r = $('req'); r.classList.remove('reveal'); void r.offsetWidth; r.classList.add('reveal'); };
  async function readCheck(answer) {
    const k = cfg.check;
    const sql = k.sql.replace(/\\{\\{([\\w.]+)\\}\\}/g, (_, p) => {
      const v = answer && at(answer, p);
      if (!/^-?\\d+$/.test(String(v))) throw new Error('console check: ' + p + ' is not a number in the answer');
      return String(v);
    });
    const r = await fetch('/__stage/sql-rows', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({sql})});
    const a = await r.json();
    if (!a.rows || a.rows.length !== 1) throw new Error('console check: expected one row, got ' + JSON.stringify(a).slice(0, 200));
    return a.rows[0][k.column];
  }
  async function check(flash, read) {
    const k = cfg.check;
    const v = read === undefined ? await readCheck() : read;
    const changed = window.consoleCheck !== undefined && String(window.consoleCheck) !== String(v);
    window.consoleCheck = v;
    $('checkLabel').textContent = k.label; $('checkValue').textContent = String(v);
    const el = $('check'); el.className = 'check on';
    if (flash && changed) { void el.offsetWidth; el.classList.add('flash'); }
  }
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
    // A run that takes a while shows its clock ticking, so a slow action (a
    // bench, a loop of single inserts) reads as work in progress, not a frozen
    // pane. Fast runs finish before it appears; every result path below
    // replaces #res, and finally stops the clock.
    let tick = null;
    const t0 = performance.now();
    const shown = setTimeout(() => {
      $('res').classList.remove('over');
      $('res').innerHTML = '<pre class="idle running">running · <span id="elapsed"></span> s</pre>';
      const up = () => { const e = $('elapsed'); if (e) e.textContent = ((performance.now() - t0) / 1000).toFixed(1); };
      up(); tick = setInterval(up, 100);
    }, 400);
    try {
      const body = cfg.action.startsWith('sql') ? {sql: cfg.request} : {query: cfg.request};
      const r = await fetch('/__stage/' + cfg.action, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
      const a = await r.json();
      const ms = performance.now() - t0;
      clearTimeout(shown); clearInterval(tick);
      const read = cfg.check ? await readCheck(a) : undefined;
      window.consoleLast = a;
      const hero = $('hero'); let value = null; let bad = false;
      if (a.columns) {
        const hc = cfg.hero && cfg.hero.column;
        $('res').innerHTML = '<table><tr>' + a.columns.map((c) => '<th>' + esc(c) + '</th>').join('') + '</tr>'
          + a.rows.map((row, i) => '<tr>' + a.columns.map((c) => {
            // A row given as a list has no column names: every cell would read NULL.
            if (Array.isArray(row)) throw new Error('console: a row must be an object keyed by column, got ' + JSON.stringify(row));
            const tint = cfg.tint && cfg.tint.column === c && cfg.tint.colors[row[c]];
            const v = esc(row[c] ?? 'NULL');
            return tint ? '<td class="tint" style="color:' + tint + '"><span>' + v + '</span></td>'
              : '<td class="' + (i === 0 && c === hc ? 'hit' : '') + '">' + v + '</td>';
          }).join('') + '</tr>').join('')
          + '</table>' + '<pre class="idle">(' + a.rows.length + ' row' + (a.rows.length === 1 ? '' : 's') + ')</pre>';
        if (hc && a.rows[0]) value = a.rows[0][hc];
      } else if (a.errors && a.errors.length) {
        $('res').innerHTML = '<pre>' + json({errors: a.errors.map((e) => ({...(e.extensions && e.extensions.actionIndex != null ? {actionIndex: e.extensions.actionIndex} : {}),
          ...(e.extensions && e.extensions.code ? {code: e.extensions.code} : {}), message: e.message}))}, '') + '</pre>';
        $('res').querySelectorAll('.s').forEach((s) => s.classList.add('e'));
        value = cfg.hero && cfg.hero.path && cfg.hero.path.startsWith('errors.') ? at(a, cfg.hero.path) : a.errors[0].message; bad = true;
      } else {
        const hp = cfg.hero && cfg.hero.path;
        const lists = [].concat(cfg.rows || []).map((r) => ({...r, list: at(a, r.path), n: r.total ? at(a, r.total) : null}));
        if (lists.length && lists.every((r) => Array.isArray(r.list))) {
          $('res').innerHTML = '<div class="lists">' + lists.map((r) => {
            const cols = r.list.length ? Object.keys(r.list[0]) : [];
            return '<div>' + (r.title ? '<p class="total">' + esc(r.title) + ' <b>' + r.list.length + '</b></p>' : '')
              + (r.n != null ? '<p class="total">total <b>' + esc(r.n) + '</b> matched · ' + r.list.length + ' returned</p>' : '')
              + '<table><tr>' + cols.map((c) => '<th>' + esc(c) + '</th>').join('') + '</tr>'
              + r.list.map((row, i) => '<tr>' + cols.map((c) => '<td data-col="' + esc(c) + '" class="' + (i === 0 && c === r.hit ? 'hit' : '') + '"'
                + (r.tone && r.tone[c] ? ' style="color:' + r.tone[c] + ';font-weight:700"' : '') + '>' + esc(row[c] ?? 'null') + '</td>').join('') + '</tr>').join('') + '</table></div>';
          }).join('') + '</div>';
        } else if (cfg.text && typeof a.text === 'string') {
          $('res').innerHTML = '<pre class="term">' + a.text.split('\\n').map((l) => /^\\S+> /.test(l) ? '<b>' + esc(l) + '</b>' : esc(l)).join('\\n') + '</pre>';
        } else if (cfg.compact) $('res').innerHTML = '<pre>' + esc(JSON.stringify(a)) + '</pre>';
        else $('res').innerHTML = '<pre>' + json(a, hp) + '</pre>';
        if (hp) value = at(a, hp);
      }
      fit();
      if (cfg.measure && !bad) {
        const rows = Number(typeof cfg.measure.rows === 'number' ? cfg.measure.rows : at(a, cfg.measure.rows));
        const rate = Math.round(rows / (ms / 1000));
        window.consoleMeasured = {rows, ms: Math.round(ms), rate};
        const unit = cfg.measure.unit || 'rows';
        $('heroLabel').textContent = (cfg.measure.label || unit + '/s') + ' · ' + rows.toLocaleString('en-US') + ' ' + unit + ' in ' + (ms / 1000).toFixed(2) + ' s';
        $('heroValue').textContent = rate.toLocaleString('en-US') + ' ' + unit + '/s';
        if (cfg.measure.vs) { $('heroX').textContent = Math.round(rate / cfg.measure.vs) + '× faster'; $('heroX').className = 'on'; }
        hero.className = 'hero on' + (cfg.measure.slow ? ' slow' : '');
        void hero.offsetWidth; hero.classList.add('flash');
      } else if (cfg.hero && value != null) {
        $('heroLabel').textContent = bad ? (cfg.hero.label || 'error') : (cfg.hero.label || cfg.hero.column || '');
        $('heroValue').textContent = cfg.hero.text || String(value);
        hero.className = 'hero on' + (bad || cfg.hero.bad ? ' bad' : '') + (cfg.hero.small ? ' small' : '');
        void hero.offsetWidth; hero.classList.add('flash');
      }
      document.body.classList.toggle('badhit', !!(cfg.hero && (bad || cfg.hero.bad))); // a bad readout's row is red too
      if (cfg.check) await check(true, read);
      window.consoleRuns++;
    } finally { clearTimeout(shown); clearInterval(tick); $('run').disabled = false; }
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
// it, with its real output); `size` is the code's font size in px. A line
// holding `fresh` (a line just written to the file) types itself in when the
// page loads. Long lines wrap under their own indent. `runSlot` keeps the run
// line's place even when `footer` is empty; window.setRun(text) fills it.
// The run line is one line (never wraps), so filling the slot moves nothing.
export function codePage(title, file, lines, {mark = [], color = (h) => h, footer = '', size = 19, fresh = '', runSlot = false} = {}) {
  const gutter = lines.some((l) => l.n != null);
  const esc = escapeHtml;
  const body = lines.map((l) => {
    if (l.gap) return `<div class="l gap"><i></i><span style="padding-left:${l.indent || 0}ch">⋯</span></div>`;
    const i = mark.findIndex((m) => l.text.includes(m));
    const f = fresh && l.text.includes(fresh) ? ' fresh' : '';
    // The indent is padding, not spaces: a long line wraps under its own
    // indent and never breaks after its leading whitespace.
    const ind = l.text.match(/^ */)[0].length;
    return `<div class="l${f}"${i >= 0 ? ` data-mark="${i}"` : ''}><i>${l.n ?? ''}</i><span${ind ? ` style="padding-left:${ind}ch"` : ''}>${color(esc(l.text.slice(ind))) || ' '}</span></div>`;
  }).join('');
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
  body{margin:0;background:#0d1117;color:#e6edf3;font:15px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;gap:12px;align-items:baseline;padding:12px 18px;background:#161b22;border-bottom:1px solid #2a313c}
  header b{flex:none;white-space:nowrap;font-weight:800;font-size:17px}header span{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:#8b949e;font:600 14px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  main{padding:14px 18px;font:${size}px/1.55 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;white-space:pre-wrap}
  .l{display:flex}.l span{flex:1;white-space:pre-wrap;word-break:break-word}
  .l.fresh span{clip-path:inset(0 100% 0 0);animation:type 1.1s steps(40,end) .35s forwards}@keyframes type{to{clip-path:inset(0 0 0 0)}}
  .run{padding:10px 18px;background:#010409;border-bottom:1px solid #2a313c;font:600 ${size}px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#3fb950;white-space:pre;overflow:hidden;text-overflow:ellipsis}
  .l{border-left:4px solid transparent;padding-left:8px;transition:background .3s,border-color .3s}
  .l i{display:${gutter ? 'inline-block' : 'none'};flex:none;width:2.6em;color:#484f58;font-style:normal}.l.gap{color:#484f58}
  .l.on{background:rgba(63,185,80,.16);border-left-color:#3fb950}
  .k{color:#79c0ff}.s{color:#a5d6ff}.f{color:#d2a8ff}
</style></head><body><header><b>${esc(title)}</b><span>${esc(file)}</span></header>${footer || runSlot ? `<div class="run" data-testid="run-line" id="run">${esc(footer) || ' '}</div>` : ''}<main>${body}</main>
<script>window.setRun = (t) => { document.getElementById('run').textContent = t; };
window.mark = (i) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', l.dataset.mark === String(i)));</script>
</body></html>`;
}

// A JSON settings section (e.g. a host's BifrostQL:Metadata) on a code page,
// keys and strings coloured.
// `collapse`: keys whose array or object body folds to an elision line (the
// file is unchanged; the beat is about the lines around it).
export function settingsPage(title, file, json, {mark = [], footer = '', size = 19, fresh = '', runSlot = false, collapse = []} = {}) {
  const str = '("(?:[^"\\\\]|\\\\.)*")';
  const color = (h) => h
    .replace(new RegExp(`^(\\s*)${str}:`), '$1<span class="k">$2</span>:')
    .replace(new RegExp(`: ${str}(,?)$`), ': <span class="s">$1</span>$2')
    .replace(new RegExp(`^(\\s*)${str}(,?)$`), '$1<span class="s">$2</span>$3')
    // A long value (a connection string) wraps after a semicolon, not mid-word.
    .replace(/(?<!&(?:amp|lt|gt));/g, ';<wbr>')
    // A state machine's move, sent->paid[accounts], stays on one line.
    .replace(/(\w+-&gt;\w+(?:\[[^\]]*\])?)(\|?)/g, '<span style="white-space:nowrap">$1</span>$2<wbr>');
  let lines = JSON.stringify(json, null, 2).split('\n').map((text) => ({n: null, text}));
  for (const key of collapse) {
    const open = lines.findIndex((l) => l.text && new RegExp(`^\\s*"${key}": [\\[{]$`).test(l.text));
    if (open < 0) throw new Error(`settingsPage: no "${key}" block to collapse`);
    const ind = lines[open].text.match(/^ */)[0];
    const close = lines.findIndex((l, i) => i > open && l.text && l.text.startsWith(ind) && /^[\]}]/.test(l.text.slice(ind.length)));
    lines = [...lines.slice(0, open + 1), {gap: true, indent: ind.length + 2}, ...lines.slice(close)];
  }
  return codePage(title, file, lines, {mark: mark.map((m) => JSON.stringify(m)), color, footer, size, fresh: fresh && JSON.stringify(fresh), runSlot});
}

// Chosen line ranges of a source file ([[from, to], ...], 1-based, inclusive)
// with their real line numbers and an elision between ranges.
export function sourcePage(title, file, text, ranges, {mark = [], footer = '', size = 19, runSlot = false} = {}) {
  const all = text.split('\n');
  const lines = [];
  ranges.forEach(([a, b], k) => {
    if (k) lines.push({gap: true});
    for (let n = a; n <= b; n++) lines.push({n, text: all[n - 1]});
  });
  const color = (h) => h.replace(/\b(use\w+|build\w+Mutation)\b/g, '<span class="f">$1</span>').replace(/(&#39;|')([^']*)'/g, '<span class="s">\'$2\'</span>');
  return codePage(title, file, lines, {mark, color, footer, size, runSlot});
}

// A recorded clip of a real program (e.g. a desktop app recorded on Windows),
// letterboxed on black, paused on its first frame until the take calls
// window.clipPlay(). window.clipReady is true once the whole clip can play;
// window.clipTime() is the playhead in seconds. `chip` is one line of small
// type in the clip's right corner, at the top or (`chipAt`) the bottom (say what the clip is).
export function clipPage(src, {chip = '', chipAt = 'top'} = {}) {
  const esc = escapeHtml;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>clip</title><style>
  html,body{margin:0;height:100%;background:#000;overflow:hidden}
  video{position:fixed;inset:0;width:100%;height:100%;object-fit:contain}
  .chip{position:fixed;${chipAt}:10px;right:12px;padding:5px 10px;border-radius:6px;background:rgba(13,17,23,.82);color:#e6edf3;font:600 13px Inter,'Segoe UI',system-ui,sans-serif}
</style></head><body><video id="v" src="${esc(src)}" preload="auto" muted playsinline></video>${chip ? `<div class="chip" data-testid="chip">${esc(chip)}</div>` : ''}
<script>
  const v = document.getElementById('v');
  window.clipReady = false;
  v.addEventListener('canplaythrough', () => { window.clipReady = true; });
  window.clipPlay = () => v.play();
  // Seek and resolve once the frame at t is shown; reject if the seek did not
  // land (a server without byte ranges resets the playhead to 0).
  window.clipSeek = (t) => new Promise((ok, fail) => {
    v.addEventListener('seeked', () => Math.abs(v.currentTime - t) < 0.25 ? ok(v.currentTime)
      : fail(new Error('clip seek to ' + t + ' s landed at ' + v.currentTime + ' s')), {once: true});
    v.currentTime = t;
  });
  window.clipTime = () => v.currentTime;
  window.clipEnded = () => v.ended;
</script></body></html>`;
}

// One database feeding two front ends, drawn from what the take started
// (the stage's state: the database, the desktop UI, the host). window.draw(n)
// reveals the picture in steps: 1 the database, 2 the desktop UI, 3 the host,
// 4 the web screen on the host.
export function diagramPage(state, dbName) {
  const esc = escapeHtml;
  const ms = (x) => (x && x.readyMs ? `ready in ${(x.readyMs / 1000).toFixed(1)} s` : '');
  const db = state.db || {};
  const rows = db.rows ? `${db.tables} tables · ${Number(db.rows).toLocaleString('en-US')} rows` : '';
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>one database</title><style>
  html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;font:16px/1.35 Inter,'Segoe UI',system-ui,sans-serif;overflow:hidden}
  .box{position:absolute;width:300px;padding:16px 20px;border-radius:14px;background:#161b22;border:2px solid #2a313c;opacity:0;transform:translateY(10px);transition:opacity .45s,transform .45s}
  .box.on{opacity:1;transform:none}
  .box b{display:block;font-size:30px;font-weight:800;letter-spacing:-.01em}
  .box span{display:block;color:#8b949e;font:600 17px 'JetBrains Mono','DejaVu Sans Mono',monospace;margin-top:4px}
  .db{left:60px;top:250px;border-color:#d29922}.db b{color:#e3b341}
  .ui{left:500px;top:110px}.host{left:500px;top:390px;border-color:#1f6feb}.app{left:920px;top:390px;width:280px;border-color:#3fb950}
  svg{position:absolute;inset:0;width:100%;height:100%}
  path{fill:none;stroke:#484f58;stroke-width:4;stroke-dasharray:700;stroke-dashoffset:700;transition:stroke-dashoffset .7s ease-out}
  path.on{stroke-dashoffset:0}path.hot{stroke:#58a6ff}
</style></head><body>
<svg viewBox="0 0 1280 720" preserveAspectRatio="none">
  <path id="e2" d="M364 300 C 440 300, 420 170, 500 170"/>
  <path id="e3" class="hot" d="M364 330 C 440 330, 420 450, 500 450"/>
  <path id="e4" class="hot" d="M804 450 L 920 450"/>
</svg>
<div class="box db" id="b1"><b>${esc(dbName)}</b><span>SQL Server · since 2010</span><span>${esc(rows)}</span></div>
<div class="box ui" id="b2"><b>bifrostui</b><span>BifrostQL's desktop editor</span><span>${esc(ms(state.ui))}</span></div>
<div class="box host" id="b3"><b>BifrostQL host</b><span>ASP.NET · appsettings.json</span><span>${esc(ms(state.host))}</span></div>
<div class="box app" id="b4"><b>Your web screen</b><span>React · @bifrostql/react</span></div>
<script>
  window.draw = (n) => {
    for (let i = 1; i <= 4; i++) {
      document.getElementById('b' + i).classList.toggle('on', i <= n);
      const e = document.getElementById('e' + i); if (e) e.classList.toggle('on', i <= n);
    }
  };
</script></body></html>`;
}

// One line of a settings file alone, in display type, inside its file's
// shape (e.g. a metadata rule that replaces code). The line is read by the
// caller from the real file. The line never wraps; on a narrow page (a split)
// its type steps down until it fits, so it is never cut at the edge.
export function rulePage(file, sub, line) {
  const esc = escapeHtml;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(file)}</title><style>
  html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;font:15px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;gap:12px;align-items:baseline;padding:12px 18px;background:#161b22;border-bottom:1px solid #2a313c}
  header b{flex:none;white-space:nowrap;font-weight:800;font-size:17px}header span{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:#8b949e;font:600 14px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  main{display:flex;flex-direction:column;justify-content:center;height:calc(100% - 50px);padding:0 50px;font:26px/1.6 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;color:#8b949e}
  .on{color:#a5d6ff;background:rgba(63,185,80,.16);border-left:6px solid #3fb950;padding:6px 16px;margin:6px 0 6px 32px;font-size:29px;white-space:nowrap}
</style></head><body><header><b>${esc(file)}</b><span>${esc(sub)}</span></header>
<main><div>"BifrostQL": { "Metadata": [</div><div class="on" data-testid="rule">${esc(JSON.stringify(line))}</div><div>] }</div></main>
<script>
  const rule = document.querySelector('.on');
  const fit = () => {
    rule.style.fontSize = '';
    for (let px = 29; rule.scrollWidth > rule.clientWidth && px > 12; px--) rule.style.fontSize = px + 'px';
  };
  fit(); new ResizeObserver(fit).observe(document.body);
</script></body></html>`;
}

// Before / after in large type, stacked so each side gets the full width: the
// old code (lines read from disk by the caller, [{n, text}]) under a BEFORE
// label, and the line that replaces it under an AFTER label. The AFTER pane is
// dimmed until window.reveal() lights it, so the take shows the old code
// first and then what replaced it, both legible together for as long as the
// take holds.
export function beforeAfterPage({before, after}) {
  const esc = escapeHtml;
  const mono = `'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace`;
  const lines = before.lines.map((l) => `<div class="l"><span class="n">${l.n}</span><span class="t">${esc(l.text)}</span></div>`).join('');
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>before / after</title><style>
  html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;font:15px/1.4 Inter,'Segoe UI',system-ui,sans-serif;overflow:hidden}
  body{display:flex;flex-direction:column;gap:22px;padding:26px 34px;box-sizing:border-box}
  section{border:1px solid #2a313c;border-radius:12px;background:#161b22;overflow:hidden;transition:opacity .45s,transform .45s}
  section.after{opacity:.12;transform:translateY(10px)}section.after.on{opacity:1;transform:none}
  h2{display:flex;align-items:baseline;gap:14px;margin:0;padding:12px 18px;border-bottom:1px solid #2a313c;font-size:17px}
  h2 em{font-style:normal;font-weight:800;font-size:15px;letter-spacing:.08em;padding:3px 12px;border-radius:999px}
  .before h2 em{color:#ff7b72;border:2px solid #ff7b72}.after h2 em{color:#3fb950;border:2px solid #3fb950}
  h2 b{font-weight:800}h2 span{color:#8b949e;font:600 14px ${mono}}h2 strong{margin-left:auto;font-size:19px;font-weight:700}
  .code{padding:12px 0;font:19px/1.55 ${mono};color:#c9d1d9}
  .l{display:flex}.n{flex:none;width:58px;padding-right:16px;text-align:right;color:#6e7681}.t{white-space:pre-wrap}
  .l:first-child .t{color:#ffa657}
  .rule{margin:18px 22px;padding:10px 18px;border-left:6px solid #3fb950;background:rgba(63,185,80,.16);color:#a5d6ff;font:600 27px ${mono};white-space:nowrap}
</style></head><body>
<section class="before" data-testid="before"><h2><em>BEFORE</em><b>${esc(before.file)}</b><span>${esc(before.sub)}</span><strong>${esc(before.caption)}</strong></h2><div class="code">${lines}</div></section>
<section class="after" id="after" data-testid="after"><h2><em>AFTER</em><b>${esc(after.file)}</b><span>${esc(after.sub)}</span><strong>${esc(after.caption)}</strong></h2><div class="rule" data-testid="rule">${esc(JSON.stringify(after.line))}</div></section>
<script>window.reveal = () => document.getElementById('after').classList.add('on');</script>
</body></html>`;
}

// A terminal in large type. The take prints what it really ran and what came
// back: window.termSet([{t: 'cmd'|'ok'|'out'|'err', s}]). `title` is the
// window's, `prompt` what the client itself shows before a command; a smaller `size`
// (px) leaves room for long answers.
export function terminalPage(title = 'Terminal', {prompt = '$', size = 34} = {}) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${title}</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden}
  header{padding:10px 18px;background:#161b22;border-bottom:1px solid #2a313c;color:#8b949e;font:600 15px Inter,'Segoe UI',system-ui,sans-serif}
  main{padding:${size < 34 ? 30 : 56}px;font:${size}px/1.6 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;white-space:pre-wrap;word-break:break-word}
  .cmd::before{content:'${prompt} ';color:#3fb950}.ok{color:#3fb950}.ok::before{content:'✓ '}.out{color:#8b949e}.err{color:#ff7b72}
  .caret{display:inline-block;width:.6em;height:1.1em;background:#e6edf3;vertical-align:text-bottom;animation:b 1s steps(1) infinite}@keyframes b{50%{opacity:0}}
</style></head><body><header>${title}</header><main id="m"><div class="cmd"><span class="caret"></span></div></main>
<script>
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  window.termSet = (lines) => {
    document.getElementById('m').innerHTML = lines.map((l) => '<div class="' + l.t + '">' + esc(l.s) + '</div>').join('');
  };
</script></body></html>`;
}
