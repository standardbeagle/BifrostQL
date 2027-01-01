// The film's own pages. Every table on them holds rows read from SQL Server
// when the page loads; every file is the one the take runs with.
import {escapeHtml as esc} from '../../stage/html.mjs';

const MONO = `'JetBrains Mono','DejaVu Sans Mono',monospace`;
const CSS = `
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{padding:14px 30px;background:#161b22;border-bottom:1px solid #2a313c;color:#8b949e;font-weight:600;font-size:18px}
  header b{color:#e6edf3;font-size:22px;margin-right:12px}
  h2{margin:0 0 10px;font-size:24px}h2 span{color:#8b949e;font-weight:600;font-size:20px;margin-left:12px}
  table{border-collapse:collapse;width:100%;font:22px/1 ${MONO}}
  th{text-align:left;color:#8b949e;font-weight:600;font-size:20px;padding:0 11px 10px;border-bottom:2px solid #2f3947}
  td{padding:13px 11px;border-bottom:1px solid #1c2330;white-space:nowrap;transition:color .4s}
  tr{transition:background .4s}tr.on{background:rgba(88,166,255,.18)}tr.on td{color:#cfe6ff}
  tr.off{background:rgba(248,81,73,.16)}tr.off td{color:#ff9d96}
  tr.new{background:rgba(63,185,80,.22)}tr.new td{color:#7ee787}`;
const page = (title, sub, css, body, script = '') => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body><header><b>${esc(title)}</b>${esc(sub)}</header>${body}<script>${script}</script></body></html>`;
const table = (columns, rows, key) => `<table><tr>${columns.map((c) => `<th>${esc(c)}</th>`).join('')}</tr>
  ${rows.map((r) => `<tr data-who="${esc(key(r))}">${r.map((v) => `<td>${esc(v)}</td>`).join('')}</tr>`).join('')}</table>`;

// A stage page (terminal, settings) at the film's type size, plus
// window.hit(...texts): marks each text wherever the page prints it.
export const large = (html, size, pad = 30) => html.replace('</head>', `<style>main{font-size:${size}px;padding:${pad}px 40px}.out{color:#c9d1d9}
  ::highlight(hit){background:#1a7f37;color:#fff}</style></head>`).replace('</body>', `<script>
  window.hit = (...texts) => {
    const found = [];
    const walk = document.createTreeWalker(document.querySelector('main'), NodeFilter.SHOW_TEXT);
    while (walk.nextNode()) for (const t of texts) {
      const at = walk.currentNode.data.indexOf(t);
      if (at >= 0) { const r = new Range(); r.setStart(walk.currentNode, at); r.setEnd(walk.currentNode, at + t.length); found.push([t, r]); }
    }
    CSS.highlights.set('hit', new Highlight(...found.map(([, r]) => r)));
    return texts.filter((t) => !found.some(([f]) => f === t)); // what the page doesn't print
  };</script></body>`);

// dbo.staff over dbo.teams. window.lit(username) lights a person's rows.
export function staffPage({columns, staff, teams}) {
  return page('Shop', 'SQL Server', 'main{padding:20px 34px}h2.second{margin-top:30px}', `<main>
    <h2>dbo.staff</h2>${table(columns, staff, (r) => r[1])}
    <h2 class="second">dbo.teams<span>members from dbo.team_members</span></h2>${table(['id', 'name', 'description', 'members'], teams, (r) => r[3])}</main>`,
  `window.lit = (who) => document.querySelectorAll('tr').forEach((tr) => tr.classList.toggle('on', !!who && (tr.dataset.who || '').split(', ').includes(who)));`);
}

// What a separate directory server would mean: the people in staff, and the
// same people again. window.step(n) reveals: 1 what Grafana wants, 2 the list
// there is, 3 the second list, 4 that list the day `leaver` is gone,
// 5 BifrostQL in its place.
export function twoListsPage(people, leaver) {
  const list = people.map(([user, name]) => `<li class="${user === leaver ? 'leaver' : ''}"><b>${esc(user)}</b><span>${esc(name)}</span></li>`).join('');
  return page('Sam, I.T.', 'sign-in for the shop\'s Grafana', `
    main{padding:24px 60px;display:grid;grid-template-columns:1fr 130px 1fr;gap:26px 0;align-items:center}
    .want{grid-column:1/4;justify-self:center;border:2px solid #f0883e;border-radius:12px;padding:16px 34px;font-size:30px;font-weight:700}
    .want span{color:#f0a35e}
    section{border:3px solid #3fb950;border-radius:14px;background:#0d1117;padding:24px 28px;height:340px;box-sizing:border-box}
    section h3{margin:0;font-size:28px}section p{margin:4px 0 18px;color:#9aa4b0;font-size:23px}
    ul{margin:0;padding:0;list-style:none;font:24px/1.9 ${MONO}}li{padding:0 10px;border-radius:6px;transition:background .4s,opacity .4s}li b{display:inline-block;width:6em;color:#79c0ff}
    .second{border-style:dashed;border-color:#8b949e}section[data-s="3"],section[data-s="5"]{grid-column:3;grid-row:2}.sync{grid-column:2;grid-row:2}
    .bifrost{display:flex;flex-direction:column;justify-content:center;text-align:center}.bifrost h3{font-size:36px;color:#7ee787}.bifrost p{font-size:27px;color:#e6edf3}
    .sync{justify-self:center;font-size:58px;color:#8b949e}
    [data-s]{opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s,border-color .4s}[data-s].on{opacity:1;transform:none}
    .stale .first .leaver{opacity:.45;text-decoration:line-through}.stale .second{border-color:#f85149}
    .stale .second .leaver{background:rgba(248,81,73,.25)}.stale .second .leaver *{color:#ff9d96}.stale .sync{color:#ff7b72}`,
  `<main><div class="want" data-s="1">Grafana wants an <span>LDAP directory</span></div>
    <section class="first" data-s="2"><h3>dbo.staff</h3><p>SQL Server, already there</p><ul>${list}</ul></section>
    <div class="sync" data-s="3" data-until="4">⇄</div><div class="sync" data-s="5">→</div>
    <section class="second" data-s="3" data-until="4"><h3>A directory server</h3><p>the same people, a second time</p><ul>${list}</ul></section>
    <section class="bifrost" data-s="5"><h3>BifrostQL</h3><p>serves the staff table<br>as the LDAP directory</p></section></main>`,
  `window.step = (n) => { document.querySelectorAll('[data-s]').forEach((e) => e.classList.toggle('on', Number(e.dataset.s) <= n && n <= Number(e.dataset.until || 9))); document.body.classList.toggle('stale', n === 4); };`);
}

// Beside Grafana: who is in which team, as SQL Server has it, over one block
// of text (lines of the real ldap.toml, or the SQL that just ran).
// window.set({rows, title, lines, mark, on, tone}).
export function sidePage() {
  return page('SQL Server', 'staff and teams', `header{padding:14px 20px}main{padding:18px 20px}table{font-size:24px}td{padding:11px 8px}th{padding:0 8px 10px}
    h2{margin:18px 0 10px}pre{margin:0;padding:14px 16px;border-radius:10px;background:#0d1117;border:1px solid #2f3947;font:22px/1.5 ${MONO};white-space:pre-wrap;word-break:break-all}
    pre div{border-radius:5px;transition:background .3s}pre div.on{background:#1a7f37;color:#fff}pre .gap{color:#6e7681}`,
  '<main><table id="t"></table><h2 id="h"></h2><pre id="p"></pre></main>', `
    const e = (s) => { const d = document.createElement('i'); d.textContent = s; return d.innerHTML; };
    window.set = ({rows, title, lines, mark = [], on = '', tone = 'on'}) => {
      if (rows) document.getElementById('t').innerHTML = '<tr><th>username</th><th>team</th><th>active</th></tr>' + rows.map((r) => '<tr data-who="' + e(r[0]) + '">' + r.map((v) => '<td>' + e(v) + '</td>').join('') + '</tr>').join('');
      document.querySelectorAll('tr[data-who]').forEach((tr) => { tr.className = tr.dataset.who === on ? tone : ''; });
      if (title) document.getElementById('h').textContent = title;
      if (lines) document.getElementById('p').innerHTML = lines.map((l) => l == null ? '<div class="gap">⋯</div>' : '<div>' + e(l) + '</div>').join('');
      document.querySelectorAll('#p div').forEach((x) => x.classList.toggle('on', mark.includes(x.textContent)));
    };`);
}
