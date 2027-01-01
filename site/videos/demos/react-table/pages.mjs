// The film's one page: a browser window around the running React app, and the
// scenes that stand over it. The app inside the window is real, and so are the
// requests, rows, files and settings, which the take hands in; only the browser's
// frame, the list of the opening and the three boxes of the map are drawn.
//
//   scene(name)                 browser | half (browser and SQL side by side) | usual | map | setup | code | host
//   go(url), address(url), lit(on)   the address bar; the reload button opens the address again
//   request({args, vars}), answer(text, tone)   the strip under the browser
//   point(box)                  outlines a part of the app
//   panel(el, {query, columns, rows, lit})      a real query and its rows, in #right or #sql
//   code({file, sub, text, size, lh, gone}), light(lines), reveal(lines), mark(words), note(big, small)
//
// The caption band leaves a film 653 px of height, so the page is that high.
import {escapeHtml as esc} from '../../stage/html.mjs';

const MONO = "'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace";
const SANS = "Inter,'Segoe UI',system-ui,sans-serif";
const USUAL = ['Count the rows', 'Sorting', 'Paging', 'Search', 'Saving', 'Error messages'];

export function deskPage() {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Orders</title><style>
  *{box-sizing:border-box}
  html,body{margin:0;background:#0d1117;color:#e6edf3;overflow:hidden;font:24px/1.35 ${SANS}}
  body{position:relative;height:653px}
  .scene{position:absolute;inset:0;background:#0d1117;opacity:0;visibility:hidden;pointer-events:none;transition:opacity 0s .3s,visibility 0s .3s}.scene.on{z-index:2;opacity:1;visibility:visible;pointer-events:auto;transition:opacity .3s}
  .live .scene{transition:opacity .3s,visibility .3s}
  .bar{display:flex;align-items:center;height:48px;padding:0 20px;gap:16px;background:#161b22;border-bottom:1px solid #2a313c;color:#9aa4b0;font-weight:600;font-size:22px}.bar b{color:#e6edf3;font:700 24px ${MONO}}
  pre{margin:0;font-family:${MONO};white-space:pre}
  .s{color:#a5d6ff}.w{color:#ff7b72}.c{color:#7ee787}
  #browser{position:absolute;left:0;top:0;width:100%;height:100%;display:flex;flex-direction:column;background:#fff;}
  #browser header{display:flex;align-items:center;gap:14px;height:58px;padding:0 14px;background:#21262d;font:600 22px ${MONO}}
  #reload{flex:none;width:42px;height:42px;border:0;border-radius:50%;background:#30363d;color:#e6edf3;font:26px/1 ${SANS};cursor:pointer}
  #bar{flex:1;min-width:0;overflow:hidden;white-space:nowrap;background:#0d1117;border-radius:21px;padding:6px 20px;border:2px solid #0d1117;transition:.3s}#bar.on{border-color:#e3b341;background:#2b2410}
  .tag{flex:none;font:700 22px ${SANS};color:#e3b341}
  #box{flex:1;min-height:0;display:flex}iframe{flex:1;border:0;background:#fff}
  #strip{height:92px;background:#0d1117;border-top:3px solid #58a6ff;padding:9px 20px;font:600 22px/1.55 ${MONO};white-space:nowrap}
  #strip div{display:flex;justify-content:space-between;gap:20px}#strip i{font:700 22px ${SANS};color:#58a6ff;margin-right:14px}
  #args{color:#d2a8ff}#vars{font-size:21px;color:#a5d6ff;font-weight:400}
  #why{color:#ff8f87;font:700 24px ${SANS}}#got{font:800 24px ${SANS};border-radius:8px;padding:1px 12px}#got.ok{color:#7ee787;background:rgba(63,185,80,.2)}#got.no{color:#ff8f87;background:rgba(248,81,73,.22)}#got.wait{color:#9aa4b0}
  .half #browser{width:520px}.half #strip,.half #browser .tag{display:none}
  #right{position:absolute;left:520px;right:0;top:0;bottom:0;padding:26px 30px;background:#0d1117;border-left:4px solid #30363d}
  #right h2{margin:0 0 20px;font-size:26px}#right .more{margin-top:14px;color:#e3b341;font-weight:700}
  #sql{position:absolute;top:278px;left:0;right:0;bottom:92px;border-top:4px solid #3fb950;background:#0d1a12;padding:22px 30px}#sql h2{margin:0 0 16px;font-size:26px}#sql .q{font-size:27px;margin-bottom:18px}#sql table{font-size:29px}.q{font-size:24px;color:#d2a8ff;margin-bottom:12px}
  table{border-collapse:collapse;font:25px/1 ${MONO}}th{text-align:left;color:#9aa4b0;font-weight:600;font-size:22px;padding:0 42px 10px 10px;border-bottom:2px solid #2f3947}
  td{padding:11px 42px 11px 10px;border-bottom:1px solid #1c2330}tr.hit td{background:rgba(63,185,80,.25);color:#fff}
  #right tr{animation:row .3s backwards}@keyframes row{from{opacity:0;transform:translateY(8px)}}
  #point{position:absolute;border:4px solid #1a7f37;border-radius:10px;opacity:0;transition:opacity .3s;pointer-events:none;z-index:3}#point.on{opacity:1}
  #usual ul{list-style:none;margin:0;padding:0;position:absolute;left:90px;right:90px;top:150px;display:grid;grid-template-columns:repeat(3,1fr);gap:26px;transition:transform .55s cubic-bezier(.6,0,.3,1),opacity .5s}
  #usual li{border:3px solid #d29922;border-radius:14px;background:#17130a;padding:34px 10px;text-align:center;font-weight:800;font-size:32px;opacity:0;transform:scale(.85);transition:.3s}#usual li.on{opacity:1;transform:none}
  #usual h1,#map h1{position:absolute;left:0;right:0;top:44px;margin:0;text-align:center;font-size:38px}
  #usual.one ul{transform:scale(.25,.1);opacity:0}#one{position:absolute;left:0;right:0;top:238px;text-align:center;opacity:0;transform:scale(.8);transition:.45s .25s}#usual.one #one{opacity:1;transform:none}
  #one pre{display:inline-block;font-size:40px;font-weight:700;border:3px solid #3fb950;background:#0d1a12;border-radius:16px;padding:26px 40px}#one p{margin:22px 0 0;font-size:30px;font-weight:700;color:#7ee787}
  #boxes{position:absolute;left:50px;right:50px;top:200px;display:flex;align-items:center}
  #boxes div{width:320px;height:220px;border:3px solid #30363d;border-radius:18px;background:#161b22;display:flex;flex-direction:column;justify-content:center;text-align:center;font-weight:800;font-size:32px;transition:.35s}#boxes div span{font-size:24px;font-weight:600;color:#9aa4b0;margin-top:8px}
  #boxes div.on{border-color:#3fb950;background:#0d1a12}#boxes div.on span{color:#7ee787}#boxes u{flex:1;height:5px;background:#58a6ff;transform-origin:left}.scene.on #boxes u{animation:line .6s .2s backwards}@keyframes line{from{transform:scaleX(0)}}
  #setup section{margin:12px 20px 0;border:3px solid #30363d;border-radius:12px;background:#0d1117;opacity:0;transform:translateY(12px);transition:.3s;padding:9px 18px 11px}#setup section.on{opacity:1;transform:none;border-color:#3fb950}#setup section.was{border-color:#30363d}
  #setup b{display:block;font-size:23px;margin-bottom:5px}#setup b span{font:600 22px ${MONO};color:#9aa4b0;margin-left:12px}#setup b i{font-style:normal;font-size:22px;float:right;color:#0b0f14;background:#e3b341;border-radius:8px;padding:1px 12px}#setup pre{font-size:23px;line-height:1.32}
  #lines{counter-reset:n}#lines div{white-space:pre;overflow:hidden;border-left:5px solid transparent;counter-increment:n;transition:height .35s,opacity .35s,background .3s}
  #lines div::before{content:counter(n);display:inline-block;width:2.1ch;margin-right:1.2ch;text-align:right;color:#6e7681}
  #lines div.gone{height:0!important;opacity:0;counter-increment:none}#lines div.on{background:rgba(63,185,80,.24);border-left-color:#3fb950}
  #lines mark{background:#e3b341;color:#0d1117;border-radius:5px;padding:0 4px;margin:0 -4px}
  #note{position:absolute;right:22px;top:84px;width:285px;border:3px solid #3fb950;border-radius:14px;background:#0d1a12;text-align:center;padding:10px 12px;font-weight:700;font-size:23px;line-height:1.25;opacity:0;transform:scale(.9);transition:.3s}#note.on{opacity:1;transform:none}#note b{display:block;font-size:42px;line-height:1.15;color:#7ee787}
  #host section{margin:18px 24px 0;border:3px solid #30363d;border-radius:14px;padding:14px 22px 18px;transition:.3s;opacity:.5}#host section.on{opacity:1;border-color:#3fb950;background:#0d1a12}
  #host h2{margin:0 0 10px;font-size:26px}#host h2 span{color:#9aa4b0;font-weight:600;font-size:22px;margin-left:12px}#host pre{white-space:pre-wrap;font-size:24px;line-height:1.5}#host pre+pre{margin-top:10px}#host pre.dim{color:#8b949e}
  #none{opacity:0!important;text-align:center;font-weight:800;font-size:29px;color:#7ee787}#none.on{opacity:1!important}
</style></head><body>
<div id="browser"><header><button id="reload" type="button" aria-label="Reload">↻</button><div id="bar"></div><span class="tag">made-up orders</span></header>
  <div id="box"></div>
  <div id="strip"><div><span><i>GraphQL</i><span id="args"></span></span><span id="got"></span></div><div><span id="vars"></span><span id="why"></span></div></div></div>
<div id="point"></div>
<div class="scene" id="right"><h2>The shop's orders, in SQL Server</h2><div class="p"></div></div>
<div class="scene" id="sql"><h2>The same order, in SQL Server</h2><div class="p"></div></div>
<div class="scene" id="usual"><h1>An orders screen needs</h1><ul>${USUAL.map((u) => `<li>${esc(u)}</li>`).join('')}</ul><div id="one"><pre></pre><p></p></div></div>
<div class="scene" id="map"><h1>What connects to what</h1><div id="boxes"><div>Shop database<span>SQL Server</span></div><u></u><div id="bifrost">BifrostQL<span>.NET library, in a host<br>that already runs</span></div><u></u><div id="react">React page<span>Sam's app</span></div></div></div>
<div class="scene" id="setup"></div>
<div class="scene" id="code"><div class="bar"><b id="file"></b><span id="sub"></span></div><div id="lines"></div><div id="note"></div></div>
<div class="scene" id="host"></div>
<script>
  const $ = (id) => document.getElementById(id);
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => '&#' + c.charCodeAt(0) + ';');
  const color = (line) => line.split(/('[^']*'|"[^"]*"|\\b(?:import|from|export|default|function|const|return|async|await|new)\\b|<\\/?[A-Z]\\w*)/).map((t, i) =>
    i % 2 ? '<span class="' + (/^['"]/.test(t) ? 's' : t[0] === '<' ? 'c' : 'w') + '">' + esc(t) + '</span>' : esc(t)).join('');
  const SCENES = ['right', 'usual', 'map', 'setup', 'code', 'host'];
  window.scene = (name) => {
    document.body.classList.toggle('live', name === 'browser'); // a scene fades in over the last one; only the browser shows through
    for (const s of SCENES) $(s).classList.toggle('on', s === (name === 'half' ? 'right' : name));
    if (name !== 'browser') { $('sql').classList.remove('on'); $('point').classList.remove('on'); }
    if (name === 'half') document.body.classList.add('half');
    else setTimeout(() => document.body.classList.remove('half'), name === 'browser' ? 0 : 320); // once the next scene covers it
  };
  // The address bar and the app.
  let now = '';
  const load = () => { const f = document.createElement('iframe'); f.name = 'page'; f.src = now; $('box').replaceChildren(f); };
  window.address = (url) => { now = url; $('bar').textContent = url.replace(/^http:\\/\\//, ''); };
  window.go = (url) => { window.address(url); load(); };
  window.lit = (on) => $('bar').classList.toggle('on', on);
  $('reload').addEventListener('click', load);
  window.request = (r) => { $('why').textContent = ''; $('args').textContent = r ? r.args : ''; $('vars').textContent = r ? r.vars : ''; $('got').textContent = r ? 'sent' : ''; $('got').className = 'wait'; };
  window.answer = (text, tone, why) => { $('why').textContent = why || ''; $('got').textContent = text; $('got').className = tone; };
  window.point = (r) => {
    if (r) Object.assign($('point').style, {left: r.x - 4 + 'px', top: r.y - 4 + 'px', width: Math.min(r.width + 8, 1278 - r.x + 4) + 'px', height: r.height + 8 + 'px'});
    $('point').classList.toggle('on', !!r);
  };
  window.panel = (el, parts, more) => {
    $(el).querySelector('.p').innerHTML = parts.map(({query, columns, rows, lit}) => '<pre class="q">' + esc(query) + '</pre><table><tr>' + columns.map((c) => '<th>' + esc(c) + '</th>').join('') + '</tr>'
      + rows.map((r, i) => '<tr class="' + (lit ? 'hit' : '') + '" style="animation-delay:' + (0.1 + i * 0.1) + 's">' + r.map((v) => '<td>' + esc(v) + '</td>').join('') + '</tr>').join('') + '</table>').join('<br>') + (more ? '<div class="more">' + esc(more) + '</div>' : '');
    $(el).classList.add('on');
  };
  window.usual = (i) => document.querySelectorAll('#usual li')[i].classList.add('on');
  window.one = (line, gives) => { $('one').firstChild.innerHTML = color(line); $('one').lastChild.textContent = gives; $('usual').classList.add('one'); document.querySelector('#usual h1').textContent = 'Sam uses'; };
  window.connect = (id) => document.querySelectorAll('#boxes div').forEach((b) => b.classList.toggle('on', b.id === id));
  window.setup = (parts) => { $('setup').innerHTML = parts.map(([title, file, lines, needs]) => '<section><b>' + esc(title) + '<span>' + esc(file) + '</span>' + (needs ? '<i>' + esc(needs) + '</i>' : '') + '</b><pre>' + lines.map(color).join('\\n') + '</pre></section>').join(''); };
  window.step = (i) => document.querySelectorAll('#setup section').forEach((s, k) => { if (k === i) s.classList.add('on'); s.classList.toggle('was', k < i); });
  // A file, line for line. gone: lines folded away until reveal(). The numbers count the lines on screen.
  window.code = ({file, sub, text, size, lh, gone = []}) => {
    $('file').textContent = file; $('sub').textContent = sub || ''; $('note').className = '';
    $('lines').style.font = '500 ' + size + 'px/' + lh + 'px ${MONO.replace(/'/g, "\\'")}';
    $('lines').innerHTML = text.replace(/\\n$/, '').split('\\n').map((l, i) => '<div style="height:' + lh + 'px" class="' + (gone.includes(i) ? 'gone' : '') + '">' + color(l) + '</div>').join('');
  };
  const lines = () => [...$('lines').children];
  window.light = (on) => lines().forEach((l, i) => l.classList.toggle('on', on.includes(i)));
  window.reveal = (on) => on.forEach((i) => { lines()[i].classList.remove('gone'); lines()[i].classList.add('on'); });
  window.mark = (word) => { for (const s of document.querySelectorAll('#lines .s')) if (s.textContent === word) s.innerHTML = '<mark>' + s.innerHTML + '</mark>'; };
  window.note = (big, small) => { $('note').innerHTML = '<b>' + esc(big) + '</b>' + esc(small); $('note').className = big ? 'on' : ''; };
  window.count = () => lines().filter((l) => !l.classList.contains('gone')).length;
  window.host = (sql, rules) => { $('host').innerHTML = '<section id="check"><h2>The rule<span>SQL Server</span></h2><pre>' + esc(sql) + '</pre></section><section id="words"><h2>The wording, and the status list<span>BifrostQL settings on the host</span></h2>'
    + rules.map((r) => '<pre class="' + (r.includes('constraint-messages') ? '' : 'dim') + '">' + esc(r) + '</pre>').join('') + '</section><section id="none">Lines about this rule in React: 0</section>'; };
  window.hostLight = (...ids) => document.querySelectorAll('#host section').forEach((s) => s.classList.toggle('on', ids.includes(s.id)));
  // What runs past an edge of the picture, and lines the note lies over.
  const texts = (e) => { const r = document.createRange(); r.selectNodeContents(e); return r.getBoundingClientRect(); };
  const under = () => { if (!$('code').matches('.on') || !$('note').matches('.on')) return []; const n = $('note').getBoundingClientRect();
    return lines().filter((l) => !l.matches('.gone') && l.textContent.trim()).filter((l) => { const b = texts(l); return b.right > n.left && b.bottom > n.top + 1 && b.top < n.bottom - 1; }).map((l) => 'under the note: ' + l.textContent.trim().slice(0, 50)); };
  window.cut = () => [...under(), ...[...document.querySelectorAll('.scene.on, #browser')].flatMap((s) => {
    const edge = s.getBoundingClientRect();
    return [...s.querySelectorAll('pre,table,h1,h2,li,section,.tag,.more,#note,#lines div:not(.gone),#args,#vars,#why,#got,#boxes div,#bar')].filter((e) => {
      if (!e.textContent || getComputedStyle(e).visibility === 'hidden' || !e.offsetParent) return false;
      const r = document.createRange(); r.selectNodeContents(e); const b = r.getBoundingClientRect();
      return b.right > edge.right + 1 || b.bottom > Math.min(653, edge.bottom) + 1 || (e.id === 'bar' && e.scrollWidth > e.clientWidth);
    }).map((e) => e.textContent.slice(0, 60));
  })];
</script></body></html>`;
}
