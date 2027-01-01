// The film's own pages, in large type. Everything they print is handed to them
// by the take or the upstream: lines read from disk, real answers, real rows.
//
//   filePage     lines of a settings file (or the environment's names), lit line by line
//   sqlPage      one SELECT and the rows it gave
//   graphqlPage  one GraphQL query, a Run button that sends it, and its answer
//   sidePage     beside the app: what the servers answered, and the connection's row
import {escapeHtml as esc} from '../../stage/html.mjs';

const MONO = "'JetBrains Mono','DejaVu Sans Mono',monospace";
const CSS = `
  *{box-sizing:border-box}
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:24px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;align-items:center;gap:14px;height:58px;padding:0 30px;background:#161b22;border-bottom:1px solid #2a313c;color:#9aa4b0;font-weight:600;font-size:23px;white-space:nowrap}
  header b{color:#e6edf3;font-size:25px}
  pre{margin:0;font:26px/1.45 ${MONO};white-space:pre}
  .k{color:#79c0ff}.s{color:#a5d6ff}.q{color:#d2a8ff}
  .lit{background:rgba(63,185,80,.26);box-shadow:0 0 0 2px #3fb950;border-radius:5px}`;
const page = (title, css, body, script = '') => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body>${body}<script>const esc = (s) => String(s ?? 'null').replace(/[&<>"']/g, (c) => '&#' + c.charCodeAt(0) + ';');${script}</script></body></html>`;

// `marks`: words; window.mark(i, …) lights the lines that hold marks[i] and dims the rest. `strip`: one line under the file.
// `notes`: {i: a label behind the line that holds marks[i]}, in another colour and type than the file.
export function filePage(title, sub, lines, marks, {size = 26, strip = '', notes = {}} = {}) {
  const line = (l) => { const i = marks.findIndex((m) => l.includes(m)); return `<div class="l" data-mark="${i}">${color(esc(l)) || ' '}${notes[i] ? `<em>${esc(notes[i])}</em>` : ''}</div>`; };
  const color = (h) => h.replace(/(&quot;(?:(?!&quot;).)*&quot;)(:?)/g, (_, s, c) => `<span class="${c ? 'k' : 's'}">${s}</span>${c}`);
  return page(title, `
  main{padding:18px 24px}.l{font:${size}px/1.5 ${MONO};white-space:pre;padding:0 14px;border-left:6px solid transparent;transition:opacity .3s,background .3s,border-color .3s}
  main.dim .l{opacity:.5}main .l.on{opacity:1;background:rgba(63,185,80,.2);border-left-color:#3fb950}
  .l em{display:inline-block;vertical-align:middle;margin-left:34px;padding:5px 18px;border:2px solid #e3b341;border-radius:999px;background:#2b2106;color:#ffd978;font:700 25px/1.2 Inter,'Segoe UI',system-ui,sans-serif}
  .strip{position:absolute;left:30px;right:30px;top:584px;padding:11px 20px;border:2px solid #2f3947;border-radius:12px;background:#0d1117;color:#c9d1d9;font-weight:600;font-size:23px;white-space:nowrap;transition:border-color .3s,background .3s}
  .strip.on{border-color:#3fb950;background:#0d1a12}.strip code{font:600 22px ${MONO};color:#7ee787}`,
  `<header><b>${esc(title)}</b>${esc(sub)}</header><main>${lines.map(line).join('')}</main>
  ${strip ? `<div class="strip">${strip}</div>` : ''}`, `
  window.mark = (...on) => { document.querySelector('main').className = on.length ? 'dim' : '';
    document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', on.includes(Number(l.dataset.mark)))); };
  window.strip = () => document.querySelector('.strip').classList.add('on');`);
}

// window.query(sql), window.result({columns, rows}), window.lit() lights the values.
export function sqlPage(title) {
  return page(title, `
  main{padding:26px 34px}main pre{font-size:34px}#r{margin-top:30px;animation:in .35s}@keyframes in{from{opacity:0;transform:translateY(8px)}}
  table{border-collapse:collapse;font:36px/1 ${MONO}}th{text-align:left;color:#9aa4b0;font-size:27px;font-weight:600;padding:0 60px 14px 14px;border-bottom:2px solid #2f3947}
  td{padding:18px 60px 18px 14px;border-bottom:1px solid #1c2330}td span{padding:5px 8px;margin:0 -8px;transition:background .3s}
  @media (max-width:800px){main{padding:26px 24px}main pre{font-size:30px}table{font-size:64px}}`,
  `<header><b>${esc(title)}</b>the shop's database</header><main><pre class="q" id="q"></pre><div id="a"></div></main>`, `
  window.query = (sql) => { document.getElementById('q').textContent = sql; document.getElementById('a').innerHTML = ''; };
  window.result = ({columns, rows}) => { document.getElementById('a').innerHTML = '<table id="r"><tr>' + columns.map((c) => '<th>' + esc(c) + '</th>').join('') + '</tr>'
    + rows.map((r) => '<tr>' + r.map((v, i) => '<td><span data-column="' + esc(columns[i]) + '">' + esc(v) + '</span></td>').join('') + '</tr>').join('') + '</table>'; };
  window.lit = (...columns) => document.querySelectorAll('td span').forEach((s) => s.classList.toggle('lit', columns.includes(s.dataset.column)));`);
}

// window.ask({who, rule, before, after}), window.add(field) types a field between the two; Run sends the query
// as it stands. The first answer stays above the second. window.runs counts the answers, window.last is the newest one.
export function graphqlPage() {
  return page('GraphQL', `
  header button{margin-left:auto;border:0;border-radius:9px;background:#238636;color:#fff;font:700 24px Inter,'Segoe UI',system-ui,sans-serif;padding:7px 26px;cursor:pointer}
  #who{border:2px solid #58a6ff;border-radius:999px;color:#79c0ff;padding:3px 18px;font-weight:700}
  #rule{padding:12px 30px;background:#0d1a12;border-bottom:1px solid #2a313c;font:600 24px ${MONO};color:#7ee787;white-space:nowrap}#rule span{font:600 22px Inter,'Segoe UI',system-ui,sans-serif;color:#9aa4b0;display:block}
  main{display:flex;height:475px}#q,#a{padding:16px 30px}#q{width:560px;border-right:1px solid #2a313c}#a{flex:1;white-space:pre-wrap;font-size:24px;line-height:1.4}
  #a small{display:block;font:600 22px/1.3 Inter,'Segoe UI',system-ui,sans-serif;color:#9aa4b0;margin-bottom:4px}#a .ok{padding:4px 12px;margin:0 -12px 12px;border-left:5px solid #3fb950}
  #new b{display:inline-block;font-weight:600}#new .lit{animation:type .55s steps(12,end)}@keyframes type{from{clip-path:inset(0 100% 0 0)}to{clip-path:inset(0)}}
  #a .e{display:block;color:#ff8f87;font-weight:700;font-size:25px;line-height:1.4;border:3px solid #f85149;border-radius:12px;background:rgba(248,81,73,.13);padding:12px 18px;overflow-wrap:anywhere}`,
  `<header><b>GraphQL</b><span id="who"></span><button type="button">Run</button></header><div id="rule"></div><main><pre id="q" class="q"></pre><pre id="a"></pre></main>`, `
  const $ = (i) => document.getElementById(i);
  let who = '', added = '';
  window.runs = 0;
  window.ask = (c) => { who = c.who; $('who').textContent = 'signed in as ' + who; $('rule').innerHTML = '<span>appsettings.json</span>' + esc(c.rule);
    $('q').innerHTML = esc(c.before) + '<span id="new"></span>' + esc(c.after); $('a').innerHTML = ''; };
  window.add = (field) => { $('new').innerHTML = '      <b class="lit">' + esc(field) + '</b>\\n'; added = field; $('a').querySelector('small').textContent = 'without ' + field; };
  const show = (v) => esc(JSON.stringify(v, null, 2)).replace(/(&#34;(?:(?!&#34;).)*&#34;)(:?)/g, (_, s, c) => '<span class="' + (c ? 'k' : 's') + '">' + s + '</span>' + c);
  document.querySelector('button').onclick = async () => {
    const r = await fetch('/__stage/graphql', {method: 'POST', body: JSON.stringify({who, query: $('q').textContent})});
    const a = window.last = await r.json();
    $('a').insertAdjacentHTML('beforeend', '<small>' + (added ? 'with ' + esc(added) : 'the answer') + '</small>'
      + (a.errors ? a.errors.map((e) => '<span class="e">' + esc(e.message) + '</span>').join('') : '<div class="ok">' + show(Object.values(a.data)[0].data) + '</div>'));
    window.runs++;
  };`);
}

// window.log([{who, text, note, old}], i): an entry with `old` is one dim line that says which step it belongs to.
// It prints what the servers answered and lights the last entries from i on;
// window.row({name: value}, lit: [names]) prints the connection's row under it.
export function sidePage() {
  return page('Beside the app', `
  header{padding:0 20px}#log{padding:10px 20px}
  .e{padding:7px 12px;margin-bottom:7px;border-left:5px solid #2f3947;animation:in .3s;transition:background .3s}@keyframes in{from{opacity:0;transform:translateX(14px)}}
  .e span{display:block;font-size:22px;font-weight:700;color:#58a6ff;line-height:1.25}.e.standin span{color:#e3b341}.e code{font:600 22px/1.35 ${MONO};display:block;white-space:nowrap}
  .e.old{border-left-color:transparent;opacity:.75;padding-bottom:0}.e.old span{color:#9aa4b0;font-weight:600}
  .e.on{background:rgba(63,185,80,.2);border-left-color:#3fb950}
  #row{position:absolute;left:0;right:0;top:276px;border-top:3px solid #2f3947}#row[hidden]{display:none}#row dl{margin:0;padding:12px 20px}
  dt{font-size:22px;color:#9aa4b0;font-weight:600}dd{margin:0 0 8px;font:600 23px/1.4 ${MONO}}dd span{display:inline-block;padding:0 7px;margin:0 -7px;transition:background .3s}#id span{font-size:22px}`,
  `<header><b>What the servers answered</b></header><div id="log"></div><div id="row" hidden><header><b>PostgreSQL</b>integration_connections</header><dl id="d"></dl></div>`, `
  const $ = (i) => document.getElementById(i);
  window.log = (entries, from = entries.length) => {
    while ($('log').children.length > entries.length) $('log').lastChild.remove();
    entries.forEach((e, i) => {
      let d = $('log').children[i];
      if (!d) { d = document.createElement('div'); $('log').append(d); }
      d.innerHTML = e.old ? '<span>' + esc(e.old) + ': ' + esc(e.text) + '</span>' : '<span>' + esc(e.who) + '</span><code>' + esc(e.text) + '</code>' + (e.note ? '<code>' + esc(e.note) + '</code>' : '');
      d.className = 'e' + (e.old ? ' old' : e.who === 'BifrostQL' ? '' : ' standin') + (i >= from ? ' on' : '');
    });
  };
  window.row = (row, lit = []) => { $('row').hidden = false;
    $('d').innerHTML = Object.entries(row).map(([k, v]) => '<dt>' + esc(k) + '</dt><dd id="' + esc(k) + '"><span class="' + (lit.includes(k) ? 'lit' : '') + '">' + esc(v) + '</span></dd>').join(''); };`);
}
