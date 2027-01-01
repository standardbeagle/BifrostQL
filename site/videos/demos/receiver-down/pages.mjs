// The film's own pages, in large type. Everything they print is handed to them
// by the take or the upstream: real answers, real rows, the stand-in's own
// output, files read from disk. Two pages are drawings and say so: the
// warehouse beside the orders table, and the usual way without an outbox.
//
//   ordersPage   the orders table from SQL Server, and who needs to hear of it
//   usualPage    save, then call: what gets lost when the call fails
//   configPage   the host's appsettings.json, framed line by line
//   deskPage     Sam's request (top left), the outbox in SQL Server (bottom
//                left), the warehouse's stand-in (right), a band for labels
//   batchPage    a batch that rolls back, and what SQL says afterwards
//
// Captions cover the lowest 67 of 720 px, so every page ends at 653.
import {settingsPage} from '../../stage/console-page.mjs';

export const STAND_IN = 'local stand-in, books nothing';
const MONO = "'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace";
const CSS = `
  *{box-sizing:border-box}
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:600 23px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  #all{position:relative;height:653px;overflow:hidden}
  h1{margin:0;font-size:24px;line-height:46px;height:46px;padding:0 24px;background:#161b22;border-bottom:1px solid #2a313c;color:#c9d1d9;white-space:nowrap}
  pre{margin:0;font:400 23px/1.4 ${MONO};white-space:pre}
  .q{color:#d2a8ff}
  table{border-collapse:collapse;font:400 22px/1.3 ${MONO}}
  th{text-align:left;font-weight:600;color:#9aa4b0;padding:5px 24px 5px 0;border-bottom:2px solid #2a313c}
  td{padding:6px 24px 6px 0;white-space:nowrap}th:first-child,td:first-child{padding-left:14px}
  tr.lit td{background:rgba(63,185,80,.2)}tr.wait td{background:rgba(227,179,65,.2)}td.hot{color:#0d1117!important;background:#e3b341!important;font-weight:700;box-shadow:-12px 0 0 #e3b341}td.hot:first-child{box-shadow:none}
  td.done{color:#7ee787;font-weight:700}td.null{color:#8b949e}
  mark{color:#fff;border-radius:6px;padding:2px 5px;margin:0 -5px;background:rgba(63,185,80,.5)}mark.bad{background:rgba(248,81,73,.55)}mark.warn{background:#e3b341;color:#0d1117}#log mark i,#log mark u{color:inherit}
  .tag{position:absolute;border:3px dashed #e3b341;border-radius:10px;color:#e3b341;background:#0d1117;font-size:23px;padding:3px 14px}
`;
const JS = `
  const $ = (id) => document.getElementById(id);
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const on = (...ids) => ids.forEach((i) => $(i).classList.add('on'));
  // [[word, class]] marked in an escaped text; a word that isn't there stops the take.
  const marked = (text, words = []) => words.reduce((h, [w, c]) => {
    if (!h.includes(esc(w))) throw new Error('not on screen: ' + w);
    return h.replace(esc(w), '<mark class="' + (c || '') + '">' + esc(w) + '</mark>');
  }, esc(text));
  // rows: [[cell]]; lit {row: class}; hot [row, column] is one cell
  const table = (columns, rows, {lit = {}, hot} = {}) => '<tr>' + columns.map((c) => '<th>' + esc(c) + '</th>').join('') + '</tr>'
    + rows.map((r, y) => '<tr class="' + (lit[r[0]] || '') + '">' + r.map((v, x) => '<td class="' + (hot && hot[0] === r[0] && hot[1] === columns[x] ? 'hot' : v === 'NULL' ? 'null' : columns[x] === 'dispatched' ? 'done' : '') + '">' + esc(v) + '</td>').join('') + '</tr>').join('');
`;
const page = (title, css, body, js) => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${title}</title><style>${CSS}${css}</style></head><body><div id="all">${body}</div><script>${JS}${js}</script></body></html>`;

// window.rows(sql, columns, rows, opts), window.hide() and window.reveal() (the table small, then growing into place), window.warehouse(), window.ships(), window.down()
export const ordersPage = () => page('Orders', `
  #left{position:absolute;left:0;top:0;bottom:0;width:770px;border-right:5px solid #21262d}#left pre{padding:18px 24px 14px;font-size:22px}
  #t{margin:8px 24px 0;font-size:30px;width:690px}#t td{padding:12px 34px 12px 0}#t th{padding-right:34px}#t td:first-child,#t th:first-child{padding-left:14px}
  #w{position:absolute;left:880px;top:215px;width:330px;height:190px;border:4px solid #58a6ff;border-radius:18px;background:#0d1117;text-align:center;padding-top:42px;font-size:34px;font-weight:800;opacity:0;transition:.4s}
  #w span{display:block;font-size:25px;color:#9aa4b0;margin-top:10px}
  #arrow{position:absolute;left:775px;top:308px;width:0;border-top:6px solid #58a6ff;transition:width .6s}#arrow.on{width:102px}
  #ships{position:absolute;left:800px;top:140px;width:460px;color:#79c0ff;font-size:27px;opacity:0;transition:.4s;text-align:center}
  #w.on,#ships.on{opacity:1}#w.down{border-color:#f85149;background:#25090c;border-style:dashed}#w.down span{color:#ff7b72;font-weight:800;font-size:28px}
`, `<div id="left"><h1>The shop's orders, in SQL Server</h1><pre class="q" id="sql"></pre><table id="t"></table></div>
  <div class="tag" style="right:22px;top:16px">drawing</div><div id="ships">every order Sam ships</div><div id="arrow"></div><div id="w">The warehouse<span id="s">needs to know</span></div>`, `
  window.rows = (sql, columns, rows, opts) => { $('sql').textContent = sql; $('t').innerHTML = table(columns, rows, opts); };
  // The film opens on the whole table growing into place: a still or nearly empty picture
  // in the first two seconds fails the pacing check.
  const SMALL = {transform: 'scale(.8)'};
  window.hide = () => { Object.assign(document.getElementById('t').style, {transformOrigin: 'left top', ...SMALL}); };
  window.reveal = () => { const t = document.getElementById('t'); t.style.transform = ''; t.animate([SMALL, {transform: 'none'}], {duration: 2400, easing: 'linear'}); };
  window.warehouse = () => on('w');
  window.ships = () => on('ships', 'arrow');
  window.down = () => { $('w').classList.add('down'); $('s').textContent = 'goes down today'; };
`);

// window.step(name): save, call, fail, lost, retries; each leaves the others standing.
export const usualPage = () => page('The usual way', `
  .b{position:absolute;border:4px solid #2f3947;border-radius:18px;background:#0d1117;text-align:center;font-size:32px;font-weight:800;display:flex;flex-direction:column;justify-content:center}
  .b span{font-size:25px;font-weight:600;color:#9aa4b0}
  #code{left:60px;top:215px;width:280px;height:200px}#db{left:860px;top:75px;width:350px;height:170px}#wh{left:860px;top:385px;width:350px;height:170px}
  .a{position:absolute;height:0;border-top:6px solid #58a6ff;left:346px;width:0;transition:width .5s;transform-origin:0 0}.a.on{width:530px}
  #a1{top:290px;transform:rotate(-13.5deg)}#a2{top:345px;transform:rotate(13.5deg)}
  .n{position:absolute;left:430px;width:330px;font-size:28px;opacity:0;transition:.35s;text-align:center}.n.on{opacity:1}#n1{top:138px}#n2{top:466px}
  #db.on{border-color:#3fb950;background:#0d1a12}#db.on span{color:#7ee787;font-weight:800}
  #wh.on{border-color:#f85149;background:#25090c;border-style:dashed}#wh.on span{color:#ff7b72;font-weight:800}#a2.bad{border-top:6px dashed #f85149}#n2.bad{color:#ff7b72}
  #r{position:absolute;left:400px;top:572px;width:640px;border:4px dashed #e3b341;color:#e3b341;border-radius:14px;padding:9px;text-align:center;font-size:27px;opacity:0;transition:.35s}#r.on{opacity:1}
`, `<div class="tag" style="left:24px;top:18px">drawing: the usual way</div>
  <div class="b" id="code">Your code</div><div class="a" id="a1"></div><div class="a" id="a2"></div>
  <div class="n" id="n1">1. save the order</div><div class="n" id="n2">2. call the warehouse</div>
  <div class="b" id="db">Your database<span id="dbs">order 1: open</span></div><div class="b" id="wh">The warehouse<span id="whs">&nbsp;</span></div>
  <div id="r">unless somebody built retries</div>`, `
  window.step = (s) => ({
    save: () => { on('a1', 'n1'); },
    call: () => { on('a2', 'n2'); },
    fail: () => { $('a2').classList.add('bad'); $('n2').classList.add('bad'); $('n2').textContent = '2. the call fails'; },
    saved: () => { on('db'); $('dbs').textContent = 'order 1: shipped'; },
    lost: () => { on('wh'); $('whs').textContent = 'never hears about it'; },
    retries: () => on('r'),
  })[s]();
`);

// `settings`: the sections of the host's own file. `mark`: what window.frame(i)
// frames. `notes`: [[text in a line, the label beside it]], always there.
export function configPage(settings, mark, notes) {
  let html = settingsPage('appsettings.json', "the BifrostQL host's settings", settings, {mark, size: 23});
  for (const [text, note] of notes) {
    const from = html.indexOf(text.replace(/"/g, '&quot;'));
    const end = html.indexOf('</div>', from);
    if (from < 0) throw new Error(`appsettings.json has no ${text}`);
    html = `${html.slice(0, end)}<em>${note}</em>${html.slice(end)}`;
  }
  return html.replace('</head>', `<style>html,body{overflow:hidden}header b{font-size:25px!important}header span{font-size:22px!important}
    main{line-height:1.38!important;padding-top:12px!important}.l{align-items:center;border:0!important;border-radius:9px}.l span{flex:0 1 auto!important}
    .l em{margin-left:26px;border:2px dashed #e3b341;border-radius:8px;color:#e3b341;padding:0 12px;font:600 22px/30px Inter,'Segoe UI',system-ui,sans-serif;white-space:nowrap}
    .l.on{background:rgba(63,185,80,.2)!important;box-shadow:inset 0 0 0 3px #3fb950}</style>
    <script>window.frame = (...is) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', is.includes(Number(l.dataset.mark ?? -1))));</script></head>`);
}

// window.ask(query) and window.answer(text, note); window.rows(columns, rows, opts);
// window.warehouse(text, up, [[word, class]]); window.band(kind, [line, ...]), a line
// {big}, {code}, {sql} or {small} in its own type; no kind takes the band away.
export const deskPage = (sql) => page('Desk', `
  #left{position:absolute;left:0;top:0;bottom:0;width:770px}
  #ask{padding:10px 24px 0;height:106px}#ans{margin:6px 20px 0;padding:3px 14px;height:80px;border-radius:12px;opacity:0;background:#0d1a12;border:2px solid #3fb950}#ans.on{opacity:1}
  #ans b{display:block;font:700 30px/1.3 ${MONO};color:#7ee787;white-space:nowrap}#ans span{color:#c9d1d9;font-size:23px}
  #box{position:absolute;top:244px;left:0;right:0}#box pre{padding:8px 24px 6px;font-size:22px;line-height:1.3}#t{margin:0 24px;width:722px}
  #right{position:absolute;left:770px;right:0;top:0;height:653px;background:#0d1117;border-left:5px solid #e3b341;transition:.4s}
  #right h1{height:92px;line-height:1.3;padding-top:9px;background:#1d1a10;color:#e6edf3;font-size:27px}#right h1 em{display:inline-block;margin-top:3px;font-style:normal;font-size:23px;line-height:30px;border-radius:7px;background:#e3b341;color:#0d1117;padding:0 10px}
  #pill{position:absolute;right:18px;top:10px;border-radius:9px;padding:2px 14px;font-size:24px;background:#238636;color:#fff}
  #right.look{box-shadow:inset 0 0 0 7px #e3b341}#right.down{border-color:#f85149;background:#17080a}#right.down #pill{background:#da3633}
  #log{padding:10px 18px;font-size:22px;line-height:1.33;color:#a9b4c0}#log .cmd{color:#e6edf3}#log .cmd::before{content:'$ ';color:#3fb950}#log i{font-style:normal;color:#7ee787;font-weight:700}#log u{text-decoration:none;color:#ff7b72;font-weight:700}
  #band{position:absolute;left:14px;right:14px;bottom:5px;height:88px;border-radius:12px;border:3px solid #58a6ff;background:#0b1a2c;color:#e6edf3;opacity:0;display:flex;flex-direction:column;justify-content:center;text-align:center;font-size:27px;line-height:1.3;transition:opacity .2s}
  #band.on{opacity:1}#band.cut{border:3px dashed #e3b341;color:#e3b341;background:#0d1117}#band.log{border-color:#e3b341;background:#1d1a10;font-size:22px;color:#c9d1d9}#band.good{border-color:#3fb950;background:#0d1a12}
  #band code{font:600 28px/1.35 ${MONO};color:#ffd58a;white-space:pre}#band code.big{font-size:42px;color:#7ee787}#band code.sql{font-size:22px;color:#d2a8ff}#band small{font-size:24px;color:#c9d1d9}
`, `<div id="left"><h1>Sam, signed in, over GraphQL</h1><pre class="q" id="ask"></pre><div id="ans"><b id="a"></b><span id="note"></span></div>
  <div id="box"><h1>The outbox, read with SQL</h1><pre class="q">${sql}</pre><table id="t"></table></div></div>
  <div id="right"><h1>The warehouse<br><em>${STAND_IN}</em></h1><div id="pill">up</div><pre id="log"></pre></div><div id="band"></div>`, `
  window.ask = (q) => { $('ask').textContent = q; $('ans').className = ''; $('a').textContent = ''; $('note').textContent = ''; };
  window.answer = (text, note) => { $('a').textContent = text; $('note').textContent = note; $('ans').className = 'on'; };
  window.rows = (columns, rows, opts) => { $('t').innerHTML = table(columns, rows, opts); };
  window.warehouse = (text, up, words) => {
    $('log').innerHTML = '<span class="cmd">node warehouse.mjs</span>\\n' + marked(text, words).replace(/signature verified|seen before/g, '<i>$&</i>').replace(/hung up before answering|[\\d:.]+ stopped/g, '<u>$&</u>');
    $('right').className = up ? '' : 'down'; $('pill').textContent = up ? 'up' : 'down';
  };
  window.look = (on) => $('right').classList.toggle('look', on);
  window.band = (kind, lines = []) => {
    $('band').classList.toggle('on', !!kind);
    if (!kind) return;
    $('band').className = kind + ' on';
    $('band').innerHTML = lines.map((l) => typeof l === 'string' ? '<div>' + esc(l) + '</div>' : l.big ? '<code class="big">' + esc(l.big) + '</code>' : l.code ? '<code>' + esc(l.code) + '</code>' : l.sql ? '<code class="sql">' + esc(l.sql) + '</code>' : '<small>' + esc(l.small) + '</small>').join('');
  };
`);

// window.ask(query, words), window.answer(message), window.order(columns, rows), window.outbox(columns, rows)
export const batchPage = (orderSql, outboxSql) => page('Batch', `
  #ask{padding:16px 24px 0;font-size:26px;line-height:1.45}
  #ans{margin:16px 24px 0;padding:10px 18px;height:104px;border:3px solid #f85149;border-radius:12px;background:#25090c;opacity:0;transition:.25s}#ans.on{opacity:1}
  #ans span{color:#c9d1d9}#ans b{display:block;font:700 30px/1.35 ${MONO};color:#ff9d96;white-space:nowrap}
  .s{position:absolute;top:376px;height:240px;border:2px solid #2a313c;border-radius:12px;overflow:hidden;opacity:0;transition:.25s}.s.on{opacity:1}.s pre{padding:12px 24px 8px}.s table{margin:0 24px;font-size:26px}
  #s1{left:24px;width:520px}#s2{left:568px;width:688px}
`, `<h1>Sam, signed in, over GraphQL: one batch</h1><pre class="q" id="ask"></pre><div id="ans"><span>the answer</span><b id="a"></b></div>
  <div class="s" id="s1"><h1>Order 1, read with SQL</h1><pre class="q">${orderSql}</pre><table id="t1"></table></div>
  <div class="s" id="s2"><h1>The outbox, read with SQL</h1><pre class="q">${outboxSql}</pre><table id="t2"></table></div>`, `
  window.ask = (q, words) => { $('ask').innerHTML = marked(q, words); };
  window.answer = (t) => { $('a').textContent = t; on('ans'); };
  window.order = (c, r) => { $('t1').innerHTML = table(c, r, {lit: {1: 'lit'}}); on('s1'); };
  window.outbox = (c, r) => { $('t2').innerHTML = table(c, r); on('s2'); };
`);
