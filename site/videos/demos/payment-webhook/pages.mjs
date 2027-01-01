// The film's own pages, in large type. Everything they print is handed to them
// by the take or the upstream: files read from disk, real answers, real rows.
//
//   orderPage   a GraphQL request and its answer, the payment waiting below it,
//               and the glue teams usually build between the two
//   filePage    the host's appsettings.json, lit line by line
//   sqlPage     excerpts of the shop's own SQL
//   deskPage    the payment provider's stand-in (top) and the shop (bottom)
import {escapeHtml as esc} from '../../stage/html.mjs';

export const STAND_IN = 'Local stand-in for the payment provider, signs like Stripe';
// What the film shows of a 1280x720 page: house.json's captionBand takes the lowest 100 of 1080 px.
export const HEIGHT = 653;
const MONO = "'JetBrains Mono','DejaVu Sans Mono',monospace";
const CSS = `
  *{box-sizing:border-box}
  html{background:#010409}
  html,body{margin:0;overflow:hidden}
  body{position:relative;height:${HEIGHT}px;color:#e6edf3;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;align-items:center;gap:14px;height:54px;padding:0 30px;background:#161b22;border-bottom:1px solid #2a313c;color:#9aa4b0;font-weight:600}
  header b{color:#e6edf3;font-size:24px}
  pre{margin:0;font:24px/1.5 ${MONO};white-space:pre}
  .q{color:#d2a8ff}.k{color:#79c0ff}.s{color:#a5d6ff}
  .st{border-radius:6px;padding:1px 2px;margin:0 -2px;transition:background .35s,box-shadow .35s}
  .lit .st.open{color:#ffc46b;background:rgba(227,179,65,.24);box-shadow:0 0 0 2px #e3b341}
  .lit .st.paid{color:#7ee787;background:rgba(63,185,80,.24);box-shadow:0 0 0 2px #3fb950}
  .caption{position:absolute;left:30px;right:30px;bottom:18px;padding:11px 22px;border-radius:12px;background:#0d1a12;border:2px solid #3fb950;color:#c8f5d0;font-weight:700;font-size:24px;text-align:center;line-height:28px;opacity:0;transition:opacity .35s}
  .caption.on{opacity:1}
  .box{border:3px dashed #d29922;border-radius:12px;background:#17130a;padding:0 18px;font-weight:800;font-size:26px;line-height:1.2;display:flex;flex-direction:column;justify-content:center;opacity:0;transform:scale(.85);transition:opacity .3s,transform .3s}
  .box span{color:#c9b27a;font-size:22px;font-weight:600;margin-top:4px}.box.on{opacity:1;transform:none}
  .box.done{border-style:solid;border-color:#3fb950;background:#0d1a12}.box.done span{color:#7ee787}
  .standin{display:inline-block;border-radius:8px;padding:4px 14px;background:#e3b341;color:#1c1400;font-weight:800;font-size:22px}`;
// Shared by the pages: a GraphQL answer on few lines, its statuses marked.
const ANSWER = `
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => '&#' + c.charCodeAt(0) + ';');
  const one = (v) => Array.isArray(v) ? '[' + v.map(one).join(', ') + ']'
    : v && typeof v === 'object' ? '{ ' + Object.entries(v).map(([k, x]) => '<span class="k">"' + esc(k) + '"</span>: '
      + (k === 'status' ? '<span class="st ' + esc(x) + '">"' + esc(x) + '"</span>' : one(x))).join(', ') + ' }'
    : typeof v === 'string' ? '<span class="s">"' + esc(v) + '"</span>' : esc(JSON.stringify(v));
  // {"data":{"orders":{"data":[rows]}}}: one row a line; anything else on one line.
  const answer = (a) => {
    const [table, list] = Object.entries(a.data || {})[0] || [];
    if (!(list && list.data && list.data.length)) return one(a);
    return '{ <span class="k">"data"</span>: { <span class="k">"' + esc(table) + '"</span>: { <span class="k">"data"</span>: [\\n'
      + list.data.map((r) => '    ' + one(r)).join(',\\n') + '\\n] } } }';
  };`;
const CAPTION = `
  window.say = (t) => { const c = document.querySelector('.caption'); if (t) c.textContent = t; c.classList.toggle('on', !!t); };`;
const page = (title, css, body, script = '') => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body>${body}<div class="caption"></div><script>${CAPTION}${script}</script></body></html>`;

// window.show(query, answer) (without an answer the query types itself), window.light(), window.end() (the answer alone, spread over the page), window.pay(event) (the payment waiting below), window.glue(i).
export function orderPage(glue) {
  return page('GraphQL', `
  main{padding:16px 34px}#a{margin-top:8px}#a.in{animation:in .5s}@keyframes in{from{opacity:0;transform:translateY(8px)}}
  #q.typing{animation:type 1.5s steps(40,end)}@keyframes type{from{clip-path:inset(0 100% 0 0)}to{clip-path:inset(0)}}header em{margin-left:auto;font-style:normal;color:#58a6ff;font-weight:700}
  .caption{top:240px;bottom:auto}
  .end main{padding-top:50px}.end pre{line-height:2.1}.end .caption{top:auto;bottom:70px;font-size:32px;padding:18px}
  .glue{position:absolute;left:34px;right:34px;top:308px;height:128px;display:grid;grid-template-columns:repeat(${glue.length},1fr);gap:18px}
  .provider{position:absolute;left:34px;right:34px;bottom:18px;height:118px;border:2px solid #2f3947;border-radius:12px;background:#0d1117;padding:16px 24px;opacity:0;transition:opacity .4s}
  .provider p{display:table;margin:12px 0 0;font:600 24px ${MONO};color:#c9d1d9}
  .event{position:absolute;left:860px;width:340px;top:550px;line-height:30px;text-align:center;border-radius:12px;background:#1f6feb;color:#fff;font-weight:800;font-size:27px;padding:10px 0;opacity:0;transition:top 2.6s cubic-bezier(.2,.7,.3,1),opacity .3s}
  .event.on{opacity:1;top:390px;animation:wait 1.6s ease-in-out 2.6s infinite alternate}.event.held{top:449px;animation:none;transition:top .5s}
  @keyframes wait{to{transform:translateY(12px)}}
  .provider.on{opacity:1}`, `<header><b>GraphQL</b>the shop's orders<em>BifrostQL · webhooks on PostgreSQL</em></header><main><pre class="q" id="q"></pre><pre id="a"></pre></main>
  <div class="provider"><span class="standin">Local stand-in for the payment provider</span><p id="p"></p></div>
  <div class="event" id="e"></div>
  <div class="glue">${glue.map(([b, s]) => `<div class="box">${esc(b)}${s ? `<span>${esc(s)}</span>` : ''}</div>`).join('')}</div>`, `${ANSWER}
  const $ = (s) => document.querySelector(s);
  window.show = (q, a) => { $('#q').textContent = q; $('#a').innerHTML = a ? answer(a) : ''; $('#q').className = a ? 'q' : 'q typing'; $('#a').className = 'in'; };
  window.light = () => { $('#a').className = 'lit'; };
  window.end = () => { document.body.className = 'end'; };
  window.pay = (event) => {
    const o = event.data.object, paid = '$' + (o.amount_total / 100).toFixed(2);
    $('#p').textContent = event.type + ', order ' + o.client_reference_id;
    $('#e').textContent = 'paid ' + paid; $('.provider').classList.add('on'); $('#e').classList.add('on');
  };
  window.glue = (i) => { $('#e').classList.add('held'); document.querySelectorAll('.box')[i].classList.add('on'); };`);
}

// JSON as a person writes it: a value that fits goes on one line.
export function jsonLines(v, {fit = 84, indent = '', key = '', last = true} = {}) {
  const flat = (x) => Array.isArray(x) ? `[ ${x.map(flat).join(', ')} ]`
    : x && typeof x === 'object' ? `{ ${Object.entries(x).map(([k, y]) => `"${k}": ${flat(y)}`).join(', ')} }` : JSON.stringify(x);
  const head = indent + (key && `"${key}": `), comma = last ? '' : ',';
  const nested = v && typeof v === 'object' && Object.values(v).some((x) => x && typeof x === 'object');
  if (!v || typeof v !== 'object' || (!nested && Object.keys(v).length < 4 && flat(v).length <= fit)) return [head + flat(v) + comma];
  const [a, b] = Array.isArray(v) ? '[]' : '{}', es = Object.entries(v);
  return [head + a, ...es.flatMap(([k, x], i) => jsonLines(x, {fit, indent: `${indent}  `, key: Array.isArray(v) ? '' : k, last: i === es.length - 1})), indent + b + comma];
}

// marks: a line holding marks[i] belongs to group i; window.mark(i) lights the group, window.mark('all') every group.
// done: the boxes of the opening this file takes care of; window.tick(i) shows one, ticked.
// secret: {title, name}, where the signing secret comes from; window.secret() shows it.
export function filePage(title, sub, lines, marks, {done = [], secret} = {}) {
  const color = (h) => h.replace(/(&quot;(?:(?!&quot;).)*&quot;)(:?)/g, (_, s, c) => `<span class="${c ? 'k' : 's'}">${s}</span>${c}`);
  return page(title, `
  main{padding:8px 20px}.l{font:22px/${done.length ? 1.24 : 1.5} ${MONO};white-space:pre;padding:0 12px;border-left:5px solid transparent;transition:opacity .3s,background .3s,border-color .3s}
  main.dim .l{opacity:.55}main .l.on{opacity:1;background:rgba(63,185,80,.2);border-left-color:#3fb950}
  .ticks{position:absolute;left:30px;right:30px;top:466px;height:60px;display:grid;grid-template-columns:repeat(${done.length},1fr);gap:18px}
  .secret{position:absolute;left:30px;right:30px;top:542px;height:93px;border:2px solid #58a6ff;border-radius:12px;background:#0b1626;padding:9px 20px;font-weight:700;font-size:22px;opacity:0;transition:opacity .3s}.secret.on{opacity:1}
  .secret code{display:block;font:600 25px/1.5 ${MONO};color:#a5d6ff}`,
  `<header><b>${esc(title)}</b>${esc(sub)}</header><main>${lines.map((l) => `<div class="l" data-mark="${marks.findIndex((ws) => ws.some((w) => l.includes(w)))}">${color(esc(l))}</div>`).join('')}</main>
  <div class="ticks">${done.map((b) => `<div class="box done">✓ ${esc(b)}</div>`).join('')}</div>${secret ? `<div class="secret">${esc(secret.title)}<code>${esc(secret.name)}</code></div>` : ''}`, `
  window.secret = () => document.querySelector('.secret').classList.add('on');
  window.mark = (i) => { document.querySelector('main').className = 'dim';
    document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', i === 'all' ? l.dataset.mark !== '-1' : l.dataset.mark === String(i))); };
  window.tick = (i) => document.querySelectorAll('.box')[i].classList.add('on');`);
}

// Excerpts of a SQL file, one at a time: [[title, [[lines], [lines]]]], each with parts that light in turn.
// window.mark(excerpt, part). `boxes`: the opening's boxes that this SQL is, shown by window.mine(i).
export function sqlPage(title, sub, excerpts, boxes) {
  const color = (h) => h.replace(/\b(CREATE TABLE|CREATE TRIGGER|CONSTRAINT|UNIQUE|AFTER INSERT ON|FOR EACH ROW EXECUTE FUNCTION|UPDATE|SET|WHERE|INSERT INTO|VALUES|PERFORM|FROM|EXCEPTION WHEN OTHERS THEN)\b/g, '<span class="k">$1</span>');
  return page(title, `
  main section{position:absolute;left:30px;right:30px;top:74px;display:none;border:2px solid #2f3947;border-radius:12px;background:#0d1117;padding:16px 20px}
  section.on{display:block;animation:in .35s}@keyframes in{from{opacity:0;transform:translateY(10px)}}
  section b{display:block;font-size:28px;margin-bottom:10px}section pre{font-size:23px;line-height:1.55;padding:9px 12px;margin-top:8px;border-left:6px solid transparent;opacity:.5;transition:opacity .3s,background .3s}
  pre.on{opacity:1!important;background:rgba(63,185,80,.18);border-left-color:#3fb950}
  .box{position:absolute;right:30px;width:460px;height:90px;bottom:88px}`,
  `<header><b>${esc(title)}</b>${esc(sub)}</header><main>${excerpts.map(([b, parts]) => `<section><b>${esc(b)}</b>${parts.map((ls) => `<pre>${color(esc(ls.join('\n')))}</pre>`).join('')}</section>`).join('')}</main>
  ${boxes.map((b) => `<div class="box done">${esc(b)}<span>yours, in SQL</span></div>`).join('')}`, `
  window.mark = (i, part) => document.querySelectorAll('section').forEach((s, k) => { s.classList.toggle('on', k === i);
    s.querySelectorAll('pre').forEach((p, j) => p.classList.toggle('on', j === part)); });
  window.mine = (i) => document.querySelectorAll('.box')[i].classList.add('on');`);
}

// window.command(text), window.printed(output), window.logged(line), window.idle() (an empty prompt), window.counts({inbox, payments}),
// window.shop({title, query, answer} | {title, query, columns, rows, lit: row index}), window.rule(text) (a metadata rule under it), window.say(caption),
// window.below({query, columns, rows, lit}), window.quiet() (without the provider's terminal, for the shop's own repair).
export function deskPage() {
  return page('The webhook', `
  .sender{height:214px;background:#0d1117;border-bottom:4px solid #e3b341;padding:11px 30px}
  .sender pre{font-size:24px;line-height:1.38;margin-top:7px}.cmd{color:#e6edf3}.cmd i{color:#e3b341;font-style:normal}.cmd em{font-style:normal;color:#ff8f87;background:rgba(248,81,73,.2);border-radius:6px;padding:0 6px;margin:0 -6px}
  .cmd.typing span{display:inline-block;animation:type .7s steps(30,end)}@keyframes type{from{clip-path:inset(0 100% 0 0)}to{clip-path:inset(0)}}
  #out{color:#9aa4b0;margin-top:0}#out b{display:inline-block;font-size:28px;line-height:1.35;border-radius:8px;padding:0 12px;margin:3px 0 0 -12px}
  #out .ok{color:#7ee787;background:rgba(63,185,80,.18)}#out .dup{color:#ffc46b;background:rgba(227,179,65,.2)}#out .no{color:#ff8f87;background:rgba(248,81,73,.2)}
  .log{height:44px;padding:0 30px;display:flex;align-items:center;font:600 22px ${MONO};color:#c9d1d9;background:#161b22;border-bottom:1px solid #2a313c;white-space:nowrap}
  .log b{font-family:Inter,'Segoe UI',system-ui,sans-serif;font-weight:800;color:#58a6ff;margin-right:14px}
  .top{display:flex;align-items:center;justify-content:space-between}#t{padding:10px 30px 4px;line-height:32px;font-size:25px;font-weight:800}
  .rule{animation:in .35s;margin-top:18px;border:2px solid #58a6ff;border-radius:12px;background:#0b1626;padding:10px 20px;font-weight:700;font-size:22px}.rule code{display:block;font:600 27px/1.5 ${MONO};color:#a5d6ff}
  #c{font-size:24px;font-weight:700;border:2px solid #2f3947;border-radius:10px;padding:2px 16px;color:#9aa4b0}#c b{color:#e6edf3}
  #c.same{animation:same .9s}@keyframes same{30%{border-color:#58a6ff;box-shadow:0 0 0 4px rgba(88,166,255,.35)}}
  #c.more{animation:more .9s}@keyframes more{30%{border-color:#3fb950;box-shadow:0 0 0 4px rgba(63,185,80,.45)}}
  #s{padding:0 30px}#s pre{font-size:24px;line-height:1.4}#r{margin-top:10px;animation:in .35s}@keyframes in{from{opacity:0;transform:translateY(8px)}}
  table{border-collapse:collapse;font:26px/1 ${MONO}}th{text-align:left;color:#9aa4b0;font-size:22px;font-weight:600;padding:0 54px 10px 14px;border-bottom:2px solid #2f3947}
  .quiet .sender{height:62px}.quiet .sender pre,.quiet .standin,.quiet .log{display:none}.quiet .top{justify-content:flex-end}#s table+pre{margin-top:18px}#s pre+table{margin-top:8px}
  td{padding:11px 54px 11px 14px;border-bottom:1px solid #1c2330;height:49px}tr.on td{background:rgba(63,185,80,.2)}tr.on.bad td{background:rgba(227,179,65,.18)}td.error{color:#ffc46b}`,
  `<div class="sender"><div class="top"><span class="standin">${esc(STAND_IN)}</span><span id="c"></span></div><pre class="cmd" id="cmd"><i>$</i></pre><pre id="out"></pre></div>
  <div class="log"><b>BifrostQL</b><span id="l"></span></div>
  <div id="t"></div><div id="s"></div>`, `${ANSWER}
  const $ = (i) => document.getElementById(i);
  const again = (e, c) => { e.className = ''; void e.offsetWidth; e.className = c; };
  window.command = (c) => { $('cmd').innerHTML = '<i>$</i> <span>' + esc(c).replace(/--secret \\S+/, '<em>$&</em>') + '</span>'; again($('cmd'), 'cmd typing'); $('out').textContent = ''; $('l').textContent = ''; };
  window.printed = (text) => { const ls = text.split('\\n'), a = ls.pop();
    $('out').innerHTML = esc(ls.join('\\n')) + '\\n<b class="' + (!a.startsWith('200') ? 'no' : a.includes('duplicate') ? 'dup' : 'ok') + '">' + esc(a) + '</b>'; };
  window.logged = (line) => { $('l').textContent = line; };
  window.idle = () => { $('cmd').innerHTML = '<i>$</i>'; $('cmd').className = 'cmd'; $('out').textContent = ''; $('l').textContent = ''; };
  let last = '';
  window.counts = (n) => { const now = n.inbox + '/' + n.payments; $('c').innerHTML = 'inbox rows <b>' + n.inbox + '</b> · payments <b>' + n.payments + '</b>'; if (last) again($('c'), now === last ? 'same' : 'more'); last = now; };
  window.shop = ({title, query, answer: a, columns, rows, lit}) => {
    $('t').textContent = title;
    $('s').innerHTML = '<pre class="q">' + esc(query) + '</pre>' + (a ? '<pre id="r" class="lit">' + answer(a) + '</pre>' : rows ? rowsOf({columns, rows, lit}) : '');
  };
  // A second query and its rows under the first.
  window.below = (q) => { $('s').insertAdjacentHTML('beforeend', '<pre class="q">' + esc(q.query) + '</pre>' + rowsOf(q)); };
  window.quiet = () => { document.body.className = 'quiet'; };
  const rowsOf = ({columns, rows, lit}) => '<table id="r"><tr>' + columns.map((c) => '<th>' + esc(c) + '</th>').join('') + '</tr>'
      + rows.map((r, i) => '<tr class="' + (i === lit ? 'on' : '') + (r[columns.indexOf('error')] ? ' bad' : '') + '">' + r.map((v, k) => '<td class="' + esc(columns[k]) + '">' + esc(v) + '</td>').join('') + '</tr>').join('') + '</table>';
  window.rule = (r) => { $('s').insertAdjacentHTML('beforeend', '<div class="rule">appsettings.json, the metadata<code>' + esc(r) + '</code></div>'); };`);
}
