// The film's own pages, in large type. What they print is handed to them by the
// take: answers from BifrostQL and the store, rows, files read from disk.
//
//   mapPage     a drawing: browser, app server, store, and the way the file goes
//   configPage  the host's appsettings.json, lit word by word
//   deskPage    a browser window with the shop's real page, what was asked and
//               answered beside it, and the two proxies' counters below, live

import {escapeHtml as esc} from '../../stage/html.mjs';

// The caption band covers the rest of the picture.
export const HEIGHT = 653;
export const STAND_IN = 'local stand-in for Amazon S3';
const MONO = "'JetBrains Mono','DejaVu Sans Mono',monospace";
const CSS = `
  *{box-sizing:border-box}
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:23px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  .standin{display:inline-block;border-radius:8px;padding:3px 12px;background:#e3b341;color:#1c1400;font-weight:800;font-size:22px}
  .pill{display:inline-block;border:2px dashed #e3b341;border-radius:8px;padding:2px 12px;color:#e3b341;font-weight:700;font-size:22px}`;
const page = (title, css, body, script) => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body>${body}<script>${script}</script></body></html>`;

// window.normal() the usual way: the file goes to the app server; window.around() it is back at the browser,
// and the way leads round the server; window.product() the server is BifrostQL; window.sign() it hands the
// browser an address; window.direct() the file goes to the store, the one time it does.
export function mapPage(file) {
  const bent = 'M345 300 C 420 300 430 500 640 500 C 850 500 860 300 935 300';
  // The file's own way: from inside the browser's box to just before the store, whose label it must not cover.
  const straight = 'M190 300 L 345 300 C 450 300 520 300 640 300 C 700 300 750 300 790 300';
  const round = 'M190 300 L 345 300 C 420 300 430 500 640 500 C 720 500 790 470 790 400';
  return page('The way of a file', `
  .box{position:absolute;border:3px solid #2f3947;border-radius:14px;background:#0d1117;padding:20px 22px;text-align:center;transition:border-color .5s,background .5s}
  .box b{display:block;font-size:34px;line-height:1.2}.box span{display:block;color:#9aa4b0;font-weight:600;margin-top:6px}
  #browser{left:35px;width:310px;top:150px;height:240px;border-color:#58a6ff}#store{left:935px;width:310px;top:150px;height:260px;border-color:#e3b341}#store.has{border-color:#3fb950;background:#0d1a12}#store #in{color:#7ee787;opacity:0;transition:opacity .3s}#store.has #in{opacity:1}#store .standin{color:#1c1400;margin-top:12px;line-height:1.25;padding:6px 10px}
  #server{left:470px;width:340px;top:70px;height:280px}#server div{transition:opacity .4s;position:absolute;left:12px;right:12px}#ours{opacity:0}
  .product #ours{opacity:1}.product #usual{opacity:0}.product #server{border-color:#3fb950;background:#0d1a12}.product #ours b{font-size:42px}.product #ours span{color:#c9d1d9;font-size:22px;white-space:nowrap}
  svg{position:absolute;z-index:1;inset:0;width:100%;height:100%}path{fill:none;stroke:#58a6ff;stroke-width:6;stroke-dasharray:14 10;opacity:0;transition:d .6s ease-in-out,opacity .4s,stroke .5s}path.on{opacity:1}path.ok{stroke:#3fb950}
  #file,#address{position:absolute;z-index:2;left:0;top:0;width:270px;padding:9px 0;border-radius:12px;text-align:center;font-weight:800;font-size:25px;line-height:1.2;color:#fff;background:#1f6feb;offset-rotate:0deg;offset-path:path('${straight}');offset-distance:0%;transition:offset-path .6s ease-in-out,offset-distance 1.2s ease-in-out,opacity .3s}
  #file span{display:block;font-size:22px;font-weight:600}#file{opacity:0}#file.on{opacity:1}
  #address{width:230px;background:#238636;opacity:0;offset-path:path('M640 340 L 190 430');transition:offset-distance 1.2s ease-in-out,opacity .3s}#address.on{opacity:1;offset-distance:100%}`,
  `<svg viewBox="0 0 1280 720"><path id="way" d="M345 300 C 450 300 520 300 640 300 C 760 300 830 300 935 300"/></svg>
  <div class="box" id="browser"><b>Browser</b><span>Sam's</span></div>
  <div class="box" id="server"><div id="usual"><b>App server</b><span>in between</span></div>
    <div id="ours"><b>BifrostQL</b><span>a .NET library</span><span>SQL schema → GraphQL API</span></div></div>
  <div class="box" id="store"><b>Store</b><span>MinIO</span><span class="standin">${STAND_IN}</span><span id="in">has trail-tent.mp4</span></div>
  <div id="address">signed address</div>
  <div id="file">${esc(file)}<span>200 MB, made-up file</span></div>`, `
  const $ = (i) => document.getElementById(i), bent = ${JSON.stringify(bent)};
  const bend = () => { $('way').style.d = 'path("' + bent + '")'; $('file').style.offsetPath = 'path("${round}")'; };
  window.normal = () => { $('way').classList.add('on'); $('file').classList.add('on'); $('file').style.offsetDistance = '75%'; };
  window.around = () => { $('file').style.offsetDistance = '0%'; setTimeout(() => { bend(); $('way').classList.add('ok'); }, 700); };
  window.product = () => document.body.classList.add('product');
  window.sign = () => $('address').classList.add('on');
  window.direct = () => { $('file').style.offsetDistance = '100%'; setTimeout(() => { $('file').classList.remove('on'); $('store').classList.add('has'); }, 1150); };`);
}

// The metadata rules of appsettings.json. groups: [[[rule, word]]]; window.mark(i, ...) lights the words of these groups,
// and the rules without one step back.
export function configPage(rules, groups, source) {
  const text = (rule, at) => {
    let h = esc(JSON.stringify(rule));
    groups.forEach((words, i) => words.filter(([r]) => r === at).forEach(([, w]) => { h = h.replace(esc(w), `<mark data-mark="${i}">${esc(w)}</mark>`); }));
    return h.replace(/(?<!&(?:#39|quot|amp|lt|gt));/g, ';<wbr>');
  };
  return page('appsettings.json', `
  header{height:56px;padding:0 30px;display:flex;align-items:center;gap:14px;background:#161b22;border-bottom:1px solid #2a313c;color:#9aa4b0;font-weight:600}header b{color:#e6edf3;font-size:25px}
  main{padding:30px 30px;font:27px/1.6 ${MONO};color:#9aa4b0}.rule{margin:0 0 20px 30px;color:#a5d6ff;word-break:break-word;transition:opacity .3s}.rule.back{opacity:.4}
  mark{white-space:nowrap;color:inherit;background:none;border-radius:6px;padding:2px 3px;margin:0 -3px;transition:background .3s,color .3s}mark.on{background:rgba(63,185,80,.38);color:#fff}
  footer{position:absolute;left:30px;right:30px;top:590px;display:flex;gap:18px}`,
  `<header><b>appsettings.json</b>the BifrostQL host</header><main><div>"Metadata": [</div>${rules.map((r, i) => `<div class="rule">${text(r, i)}${i < rules.length - 1 ? ',' : ''}</div>`).join('')}<div>]</div></main>
  <footer><span class="standin">MinIO: ${STAND_IN}</span><span class="pill">${esc(source)}</span></footer>`, `
  window.mark = (...is) => {
    document.querySelectorAll('mark').forEach((m) => m.classList.toggle('on', is.includes(Number(m.dataset.mark))));
    document.querySelectorAll('.rule').forEach((r) => r.classList.toggle('back', !r.querySelector('mark.on')));
  };`);
}

// window.go(url) opens the shop's page; window.solo(on) shows the browser alone, window.arrive() lets it come closer, window.big(on) the counters alone;
// window.panel({title, pill, rows: [{t: 'cmd'|'out'|'note'|'big', s, good: [words], bad: [words]}]});
// window.about(whose, how) names the counters, window.lit(i) lights one. window.seen keeps what the store's counter showed.
export function deskPage() {
  return page('The shop', `
  #left{position:absolute;left:0;top:0;width:580px;height:493px;display:flex;flex-direction:column;background:#fff}
  .bar{flex:none;height:52px;display:flex;align-items:center;gap:14px;padding:0 14px;background:#21262d;font:600 22px ${MONO}}.bar span{flex:1;background:#0d1117;border-radius:18px;padding:3px 18px;white-space:nowrap}.bar em{display:none;font:600 22px Inter,sans-serif;color:#9aa4b0}
  iframe{flex:1;border:0;width:100%}
  #panel{position:absolute;left:580px;right:0;top:0;height:493px;padding:14px 13px 0;overflow:hidden;border-left:3px solid #2f3947}
  #panel h2{margin:0 0 8px;font-size:27px;line-height:1.25}#panel .pill{margin:0 0 8px}
  .r{white-space:pre-wrap;word-break:break-word;font:22px/1.4 ${MONO};margin-bottom:6px;animation:in .3s}@keyframes in{from{transform:translateY(8px)}}
  .cmd{color:#d2a8ff}.out{color:#c9d1d9}.note{font:600 23px/1.35 Inter,'Segoe UI',system-ui,sans-serif;color:#9aa4b0}.big,.huge{font-size:32px;font-weight:700;color:#e6edf3}.huge{font-size:42px;margin-bottom:20px}
  .r mark{color:#fff;border-radius:5px;padding:1px 3px;margin:0 -3px}.good{background:rgba(63,185,80,.45)}.bad{background:rgba(248,81,73,.5)}
  #counters{position:absolute;left:0;right:0;top:493px;height:160px;background:#0d1117;border-top:3px solid #2f3947;padding:10px 18px}
  #head{display:flex;align-items:center;gap:20px;height:34px;color:#9aa4b0;font-weight:600;white-space:nowrap}#head b{color:#e6edf3}#head .standin{margin-left:auto}
  #cells{display:grid;grid-template-columns:1fr 1fr;gap:16px;margin-top:8px}
  .c{border:2px solid #2f3947;border-radius:10px;padding:5px 18px;height:90px;transition:background .3s,border-color .3s}.c b{display:block;color:#c9d1d9;font-size:23px}
  .c strong{font:700 34px/1.2 ${MONO}}.c i{font:600 22px ${MONO};color:#9aa4b0;margin-left:18px}.c.on{border-color:#3fb950;background:#0d1a12}.c.on strong{color:#7ee787}#c2{display:none}
  .solo #left,.big #counters{width:100%;height:653px;top:0}.solo .bar em{display:block}.solo #panel,.solo #counters,.big #left,.big #panel{display:none}
  .big #counters{border:0;padding:26px 50px}.big #head{font-size:25px}.big #cells{grid-template-columns:1fr;gap:20px;margin-top:22px}.big #c2{display:block}
  .big .c{height:160px;padding:20px 34px}.big .c b{font-size:30px}.big .c strong{font-size:58px}.big .c i{font-size:28px;margin-left:34px}`,
  `<div id="left"><div class="bar"><span id="addr"></span><em>Sam, signed in off camera</em></div><iframe name="shop" id="shop"></iframe></div>
  <div id="panel"></div>
  <div id="counters"><div id="head"><b id="about"></b><span id="how"></span><span class="standin">MinIO: ${STAND_IN}</span></div>
    <div id="cells"><div class="c" id="c0"><b>Browser ↔ BifrostQL</b><strong></strong><i></i></div><div class="c" id="c1"><b>Browser ↔ store</b><strong></strong><i></i></div><div class="c" id="c2"><b>BifrostQL ↔ store</b><strong></strong><i></i></div></div></div>`, `
  const $ = (i) => document.getElementById(i);
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const short = (n) => n < 1000 ? n + ' bytes' : n < 1e6 ? (n / 1e3).toFixed(1) + ' KB' : (n / 1e6).toFixed(1) + ' MB';
  window.seen = [];
  const count = async () => {
    const n = await (await fetch('/__stage/counters', {method: 'POST'})).json();
    [n.bifrost, n.store, n.server].forEach((v, i) => { const c = $('c' + i); c.querySelector('strong').textContent = short(v); c.querySelector('i').textContent = v < 1000 ? '' : v.toLocaleString('en-US') + ' bytes'; });
    if (window.seen.at(-1) !== n.store) window.seen.push(n.store);
  };
  (async () => { for (;;) { await count().catch(() => {}); await new Promise((r) => setTimeout(r, 90)); } })();
  window.go = (url) => { $('shop').src = url; $('addr').textContent = url.replace('http://', ''); };
  window.arrive = () => $('left').animate([{transform: 'scale(.9)'}, {transform: 'none'}], {duration: 2600, easing: 'ease-in-out'});
  window.solo = (on) => document.body.classList.toggle('solo', on);
  window.big = (on) => document.body.classList.toggle('big', on);
  window.about = (t, how = 'counted both ways by two small proxies') => { $('about').textContent = t; $('how').textContent = how; window.seen = []; };
  window.lit = (...is) => [0, 1, 2].forEach((i) => $('c' + i).classList.toggle('on', is.includes(i)));
  let shown = '';
  window.panel = ({title, pill, rows}) => {
    const html = rows.map((r) => {
      let h = esc(r.s);
      for (const k of ['good', 'bad']) for (const w of r[k] || []) { if (!h.includes(esc(w))) throw new Error('not in the text: ' + w); h = h.replace(esc(w), '<mark class="' + k + '">' + esc(w) + '</mark>'); }
      return '<div class="r ' + r.t + '">' + h + '</div>';
    });
    // The same panel again: only what changed is drawn anew.
    if (shown !== title) $('panel').replaceChildren();
    shown = title;
    if (!$('panel').children.length) $('panel').innerHTML = '<h2>' + esc(title) + '</h2><div class="pill"></div><div></div>';
    const [, p, box] = $('panel').children;
    p.textContent = pill || ''; p.style.display = pill ? '' : 'none';
    html.forEach((h, i) => { if (!box.children[i]) box.insertAdjacentHTML('beforeend', h); else if (box.children[i].outerHTML !== h) { const t = document.createElement('div'); t.innerHTML = h; t.firstChild.style.animation = 'none'; box.children[i].replaceWith(t.firstChild); } });
    while (box.children.length > html.length) box.lastChild.remove();
  };`);
}
