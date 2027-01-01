// The film's own pages.
//
//   drawingPage()   Ada's phone: the mail, the order number in the address, and
//                   the account form. A drawing, and labelled "Drawing" all the time.
//   browserPage()   a browser window's frame. What stands inside is the real
//                   page from the real host; the address is the one it was given.
//   requestsPage()  the requests the shop's page sent, as Chromium reported them.
//   terminalPage()  commands that ran and what they printed, words in it marked.
//   bigHeader(html) a stage code page with a title bar a small player can read.
import {escapeHtml as esc} from '../../stage/html.mjs';

const MONO = "'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace";
const SANS = "Inter,'Segoe UI',system-ui,sans-serif";

export const bigHeader = (html) => html.replace('</head>',
  '<style>header b{font-size:25px!important}header span{font-size:22px!important}</style></head>');

// window.invoice() Ada's invoice opens, window.digit() the address changes,
// window.other() another customer's invoice stands there, window.form() the shop
// asks for an account instead, window.secret() the address holds a secret, no number.
export function drawingPage() {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Drawing</title><style>
  html,body{margin:0;height:100%;background:#0d1117;color:#1c2733;overflow:hidden;font:25px/1.35 ${SANS}}
  .label{position:fixed;right:80px;top:30px;z-index:9;border:3px dashed #e3b341;border-radius:10px;color:#e3b341;background:#0d1117;font-weight:700;font-size:25px;padding:5px 16px}
  .phone{position:absolute;top:34px;width:400px;height:585px;box-sizing:border-box;border:10px solid #30363d;border-radius:42px;background:#fff;overflow:hidden}
  #mail{left:110px;padding:30px 26px}#web{left:640px;opacity:0;transform:translateX(-50px);transition:.35s}#web.on{opacity:1;transform:none}
  small{display:block;color:#57606a;font-size:22px}h2{margin:10px 0 20px;font-size:36px;line-height:1.18}p{margin:0 0 22px}
  .link{color:#0969da;font-weight:700;font-size:28px;text-decoration:underline}
  .bar{background:#e7ebf0;padding:26px 22px 18px;font:600 30px ${MONO}}
  .n{display:inline-block;border-radius:8px;padding:0 9px;background:#f5d67b;transition:background .3s}
  .body{padding:18px 26px}.body div{font-size:27px;margin-bottom:8px}
  em{font-style:normal;border-radius:8px;transition:.3s}.other .n,.other em{background:#cf222e;color:#fff}.other em{padding:0 10px;margin-left:-4px}
  #account{display:none}.form #account{display:block}.form #open{display:none}
  #account .field{font-size:25px;border:2px solid #8c959f;border-radius:8px;padding:10px 14px;margin:0 0 15px;color:#57606a}
  #account .go{font-size:26px;background:#24292f;color:#fff;border-radius:8px;text-align:center;padding:12px;font-weight:700;margin:0}
</style></head><body><div class="label" id="label">Drawing</div>
<div class="phone" id="mail"><small>To: Ada Park</small><h2>Your invoice</h2><p>Hi Ada, thanks for your order. Your invoice is ready.</p><span class="link" id="link">Open your invoice</span></div>
<div class="phone" id="web"><div class="bar">…/invoice/<span class="n" id="num">1</span></div>
  <div class="body" id="open"><h2>Invoice <span id="no">1</span> for<br><em id="who">Ada Park</em></h2><div id="what1">1 trail tent</div><div id="what2">2 headlamps</div></div>
  <div class="body" id="account"><h2>Make an account to see it</h2><div class="field">E-mail</div><div class="field">New password</div><div class="field">Repeat password</div><div class="go">Create account</div></div></div>
<script>
  const $ = (id) => document.getElementById(id);
  window.arrive = () => { $('mail').animate([{transform: 'translateX(-80px) scale(.84)'}, {transform: 'none'}], {duration: 2600, easing: 'linear'}); };
  window.invoice = () => $('web').classList.add('on');
  window.digit = () => { $('num').textContent = '2'; };
  window.other = () => { $('no').textContent = '2'; $('who').textContent = 'Ben Ortiz'; $('what1').textContent = '1 camp stove'; $('what2').textContent = ''; $('web').classList.add('other'); };
  window.secret = () => { $('web').querySelector('.bar').firstChild.textContent = '…/i/#'; $('num').textContent = '9F3A71C0…'; $('no').textContent = '1'; $('who').textContent = 'Ada Park'; $('what1').textContent = '1 trail tent'; $('what2').textContent = '2 headlamps'; $('web').className = 'phone on'; };
  window.form = () => { $('num').textContent = '1'; $('web').className = 'phone on form'; };
</script></body></html>`;
}

// window.type(url) puts an address in the bar, window.go(url) opens it, and the
// reload button loads the same address again. window.point(box) outlines a part of
// the page inside. Only the secret's first characters
// show; window.lit(true) marks them.
export function browserPage() {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Browser</title><style>
  html,body{margin:0;height:100%;background:#fff;overflow:hidden;display:flex;flex-direction:column}
  header{display:flex;align-items:center;gap:14px;padding:11px 16px;background:#21262d;font:600 24px ${MONO};color:#e6edf3}
  button{flex:none;width:44px;height:44px;border:0;border-radius:50%;background:#30363d;color:#e6edf3;font:28px/1 ${SANS};cursor:pointer}
  #bar{flex:1;min-width:0;overflow:hidden;white-space:nowrap;background:#0d1117;border-radius:22px;padding:7px 22px}
  #bar b{font-weight:600;border-radius:6px;padding:2px 5px;margin:0 -3px;transition:.3s}#bar b.on{background:#e3b341;color:#0d1117}
  #tag{flex:none;font:600 22px ${SANS};color:#9aa4b0}
  #tag{border:3px solid transparent;border-radius:10px;padding:3px 10px;transition:.3s}#tag.on{border-color:#3fb950;color:#e6edf3}
  #point{position:fixed;box-sizing:border-box;border:4px solid #1a7f37;border-radius:10px;opacity:0;transition:.35s;pointer-events:none}#point.on{opacity:1}
  #box{flex:1;display:flex}iframe{flex:1;border:0;background:#fff}
  @media (max-width:600px){header{font-size:22px;gap:10px;padding:11px}#bar{padding:7px 14px}#tag,#host{display:none}}
</style></head><body><header><button id="reload" type="button" aria-label="Reload">↻</button><div id="bar"></div><span id="tag">new window, not signed in</span></header><div id="box"></div><div id="point"></div>
<script>
  let now = '';
  const $ = (id) => document.getElementById(id);
  const esc = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;');
  const load = () => { const f = document.createElement('iframe'); f.name = 'page'; f.src = now; $('box').replaceChildren(f); };
  window.type = (url) => { now = url; const u = new URL(url); $('bar').innerHTML = '<span id="host">' + esc(u.host) + '</span>' + esc(u.pathname) + '#<b id="secret">' + esc(u.hash.slice(1, 15)) + '…</b>'; };
  window.go = (url) => { window.type(url); load(); };
  window.lit = (on) => $('secret').classList.toggle('on', on);
  window.point = (r) => { // r: a box inside the page, or nothing
    const p = $('point'), b = $('box').getBoundingClientRect();
    if (r) Object.assign(p.style, {left: b.x + r.x + 'px', top: b.y + r.y + 'px', width: r.width + 'px', height: r.height + 'px'});
    p.classList.toggle('on', !!r);
  };
  $('reload').addEventListener('click', load);
</script></body></html>`;
}

// window.list([{method, url, status, body}]), the secret in a body cut after its
// first characters; an address without the secret says so; a click on a request shows its body.
// The empty <s> in a row is where the mouse can click without covering a word.
export function requestsPage() {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Requests</title><style>
  html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;overflow:hidden;font:600 25px/1.4 ${MONO}}
  header{padding:14px 22px;background:#161b22;border-bottom:1px solid #2a313c;color:#c9d1d9;font:600 23px ${SANS}}
  .r{display:flex;gap:20px;align-items:center;padding:20px 22px;border-bottom:1px solid #2a313c;cursor:pointer}.r.on{background:rgba(88,166,255,.16)}
  .r i{font-style:normal;color:#79c0ff;width:3.2em}.r span{flex:1}.r s{flex:none;width:100px;height:40px}.r em{display:block;font:600 22px ${SANS};color:#9aa4b0;transition:.3s}.clear .r em{color:#3fb950}.r u{text-decoration:none;color:#3fb950}
  #body{display:none;padding:22px;font-weight:400}#body.on{display:block}#body b{display:block;font:600 23px ${SANS};color:#9aa4b0;margin-bottom:12px}
  #body code{font:inherit;white-space:pre-wrap;word-break:break-word}mark{background:#e3b341;color:#0d1117;border-radius:6px;padding:2px 5px}
</style></head><body><header>What this browser sent for the page</header><div id="rows"></div><div id="body"><b>body of the request</b><code id="text"></code></div><script>
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;');
  window.list = (rows) => {
    document.getElementById('rows').replaceChildren(...rows.map((r) => {
      const e = document.createElement('div');
      e.className = 'r'; e.dataset.method = r.method;
      e.innerHTML = '<i>' + esc(r.method) + '</i><span>' + esc(r.url) + (r.without ? '<em>no secret in the address</em>' : '') + '</span><s></s><u>' + esc(r.status) + '</u>';
      e.onclick = () => {
        if (!r.body) return;
        e.classList.add('on');
        const {query, variables} = JSON.parse(r.body);
        document.getElementById('text').innerHTML = '{"query": "' + esc(query.trim().split(/[\\s(]+/).slice(0, 2).join(' ')) + ' …",\\n "variables": {"token": "<mark>' + esc(variables.token.slice(0, 14)) + '…</mark>"}}';
        document.getElementById('body').className = 'on';
      };
      return e;
    }));
  };
</script></body></html>`;
}

// window.termSet([{t: 'cmd'|'out', s, bad: [words], good: [words]}]) and
// window.strip(file, line), one line of a settings file under it; both answer
// false when something is cut off. Commands have their own size (cmd), and so has
// what is marked bad (verdict).
export function terminalPage(title, {prompt = '$', size = 22, cmd = size, verdict = size} = {}) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden}
  header{padding:14px 22px;background:#161b22;border-bottom:1px solid #2a313c;color:#c9d1d9;font:600 23px ${SANS}}
  main{padding:20px 22px;font:${size}px/1.45 ${MONO};white-space:pre-wrap;word-break:break-word}
  .cmd{color:#e6edf3;font-size:${cmd}px}.cmd::before{content:'${prompt} ';color:#3fb950}.out{color:#a9b4c0;margin-bottom:20px}
  mark{color:#fff;border-radius:5px;padding:1px 3px;margin:0 -3px}.bad{background:rgba(248,81,73,.5);font-size:${verdict}px}.good{background:rgba(63,185,80,.45)}
  #strip{display:none;margin:0 22px;border:2px solid #3fb950;border-radius:10px;background:#0d1a12;padding:12px 20px;font:${size}px/1.5 ${MONO}}#strip.on{display:block}
  #strip b{display:block;font:600 23px ${SANS};color:#c9d1d9}#strip span{color:#a5d6ff}
</style></head><body><header>${esc(title)}</header><main id="m"></main><div id="strip"><b id="file"></b><span id="line"></span></div><script>
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const fits = (id) => document.getElementById(id).getBoundingClientRect().bottom <= Math.min(window.innerHeight, 653); // the caption band leaves the film 653 px
  window.strip = (file, line) => {
    document.getElementById('file').textContent = file; document.getElementById('line').textContent = line; document.getElementById('strip').className = 'on';
    return fits('strip');
  };
  window.termSet = (lines) => {
    const m = document.getElementById('m');
    m.innerHTML = lines.map((l) => {
      let h = esc(l.s).replace('--json', '<span style="white-space:nowrap">--json</span>');
      for (const k of ['bad', 'good']) for (const w of l[k] || []) {
        if (!h.includes(esc(w))) throw new Error('not in the output: ' + w);
        h = h.replace(esc(w), '<mark class="' + k + '">' + esc(w) + '</mark>');
      }
      return '<div class="' + l.t + '">' + h + '</div>';
    }).join('');
    return fits('m');
  };
</script></body></html>`;
}
