// The film's own pages. What they hold was read from SQL Server or the
// host's settings when the page loaded.
import {escapeHtml as esc} from '../../stage/html.mjs';

const CSS = `
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:24px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{padding:14px 30px;background:#161b22;border-bottom:1px solid #2a313c;color:#9aa4b0;font-weight:600;font-size:20px}
  header b{color:#e6edf3;font-size:23px;margin-right:12px}
  main{padding:24px 34px;box-sizing:border-box}
  td,th,pre{font-family:'JetBrains Mono','DejaVu Sans Mono',monospace}
  .fade{opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}.fade.on{opacity:1;transform:none}`;
const SHOW = `window.reveal = (...ids) => ids.forEach((id) => document.getElementById(id).classList.add('on'));`;
const page = (title, sub, css, body, script = '') => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body><header><b>${esc(title)}</b>${esc(sub)}</header><main>${body}</main><script>${SHOW}${script}</script></body></html>`;

const LIST = `ul{display:grid;grid-template-columns:1fr 1fr;gap:8px 34px;margin:14px 0 0;padding:0;list-style:none;font-size:26px}li::before{content:'+ ';color:#e3b341;font-weight:700}`;

// SQL Server's products table. window.col(...names) lights columns;
// reveal('work') shows what a feed of its own would take.
export function tablePage({columns, rows}) {
  const cls = (c) => `c-${c}${c === 'price' ? ' num' : ''}`;
  return page('dbo.products', 'SQL Server', `
    table{border-collapse:collapse;width:100%;font-size:23px;line-height:1}
    th{text-align:left;color:#9aa4b0;font-size:22px;padding:12px 14px 16px;border-bottom:2px solid #2f3947}
    td{padding:24px 14px;border-bottom:1px solid #1c2330;white-space:nowrap}.num{text-align:right}
    td,th{transition:background .35s,color .35s}.lit{background:rgba(88,166,255,.16)}th.lit{color:#79c0ff}
    #work{border:2px solid #d29922;border-radius:12px;background:#0d1117;padding:22px 28px;margin-top:42px}h2{margin:0;font-size:30px;color:#e3b341}${LIST}`,
  `<table><tr>${columns.map((c) => `<th class="${cls(c)}">${esc(c)}</th>`).join('')}</tr>
    ${rows.map((r) => `<tr>${r.map((v, i) => `<td class="${cls(columns[i])}">${esc(v)}</td>`).join('')}</tr>`).join('')}</table>
    <div class="fade" id="work"><h2>Usually somebody writes an endpoint</h2><ul><li>query the table</li><li>write Atom XML</li><li>check who is asking</li><li>keep it running</li></ul></div>`,
  `window.col = (...names) => document.querySelectorAll('td,th').forEach((c) => c.classList.toggle('lit', names.some((n) => c.classList.contains('c-' + n))));`);
}

// The trouble, and the way round it: reveal('reader'), then reveal('chain').
export function troublePage() {
  return page('A new tent at Mia\'s shop', 'and Leo never heard', `
    section{border:2px solid #2f3947;border-radius:12px;background:#0d1117;padding:22px 32px;margin-bottom:24px}
    h2{margin:0;font-size:34px}p{margin:8px 0 0;color:#b1bac4;font-size:27px}#mail{border-color:#f85149}#mail p{color:#ff7b72}#reader{border-color:#58a6ff}
    #chain{display:grid;grid-template-columns:1fr auto 1fr auto 1fr;gap:18px;align-items:center;margin-top:36px}
    #chain div{border:2px solid #3fb950;border-radius:12px;background:#0d1117;padding:22px 10px;text-align:center;font-size:28px;font-weight:700}#chain small{display:block;font-weight:400;font-size:22px;color:#b1bac4;margin-top:4px}#chain i{font-style:normal;color:#3fb950;font-size:40px}`,
  `<section class="fade" id="mail"><h2>The email to Leo</h2><p>nobody remembered to send it</p></section>
    <section class="fade" id="reader"><h2>Leo's feed reader</h2><p>where Leo already reads the news</p></section>
    <div class="fade" id="chain"><div>products<small>SQL Server</small></div><i>&#8594;</i><div>BifrostQL<small>in front of it</small></div><i>&#8594;</i><div>a feed<small>for any reader</small></div></div>`);
}

// The host's appsettings.json, the parts this film is about. The metadata
// rule is one string; it wraps after each semicolon, and window.part(...names)
// lights the settings named.
export function settingsPage({connection, rule}) {
  const [, table, body] = /^(.*?\{)\s*(.*)\s\}$/.exec(rule);
  const parts = body.split(/;\s*/).map((p) => {
    const i = p.indexOf(':');
    const [k, v] = [p.slice(0, i), p.slice(i + 1).trim()];
    return `<div class="l part wrap" data-k="${esc(k)}"><span class="in"></span><i class="k">${esc(k)}</i>: <b>${esc(v)}</b>;</div>`;
  }).join('').replace(/;<\/div>$/, '</div>');
  return page('appsettings.json', 'the BifrostQL host', `
    main{font:27px/1.55 'JetBrains Mono','DejaVu Sans Mono',monospace;white-space:pre}
    .l{border-left:4px solid transparent;padding-left:10px;transition:background .3s,border-color .3s}
    main{counter-reset:line}.l::before{counter-increment:line;content:counter(line);display:inline-block;width:2ch;margin-right:2ch;text-align:right;color:#6e7681}.l.wrap::before{counter-increment:none;content:'\\21aa'}.l.wrap .in{padding-left:8ch}
    .l.on{background:rgba(63,185,80,.17);border-left-color:#3fb950}i{font-style:normal}b{font-weight:400;color:#a5d6ff}.k{color:#79c0ff}`,
  `<div class="l">{</div><div class="l" data-k="db">  <i class="k">"ConnectionStrings"</i>: { <i class="k">"bifrost"</i>: "<b>${esc(connection)}</b>" },</div><div class="l">  <i class="k">"BifrostQL"</i>: {</div><div class="l">    <i class="k">"Metadata"</i>: [</div><div class="l" data-k="table">      "<b>${esc(table)}</b></div>${parts}<div class="l wrap">      <b>}</b>"</div><div class="l">    ]</div><div class="l">  }</div><div class="l">}</div>`,
  `window.part = (...ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(l.dataset.k)));`);
}

// A terminal like stage/console-page.mjs's, in a size that holds a whole
// answer. window.term([{cmd, prompt, typed}|{out}], [text, ...]): `typed`
// commands type themselves in; the texts named are marked in the output.
export function terminalPage(title) {
  return page(title, '', `
    main{padding:30px 34px;font:26px/1.55 'JetBrains Mono','DejaVu Sans Mono',monospace;white-space:pre-wrap;word-break:break-word}
    .cmd{margin-top:18px}.cmd:first-child{margin-top:0}.cmd i{font-style:normal;color:#3fb950}.out{color:#b1bac4}
    mark{background:rgba(63,185,80,.25);color:#7ee787;border-radius:4px;padding:1px 3px;margin:0 -3px}mark.bad{background:rgba(248,81,73,.25);color:#ff7b72}`, '', `
    const main = document.querySelector('main');
    let run = 0;
    const put = (el, text, marks, bad) => {
      for (let rest = text; rest;) {
        const hit = marks.map((m) => [rest.indexOf(m), m]).filter(([i]) => i >= 0).sort((a, b) => a[0] - b[0] || b[1].length - a[1].length)[0];
        if (!hit) { el.append(rest); break; }
        el.append(rest.slice(0, hit[0]));
        const m = document.createElement('mark');
        m.textContent = hit[1]; m.className = bad ? 'bad' : '';
        el.append(m); rest = rest.slice(hit[0] + hit[1].length);
      }
    };
    window.term = async (lines, marks = [], bad = false) => {
      const mine = ++run;
      main.textContent = '';
      for (const l of lines) {
        const div = document.createElement('div');
        div.className = l.cmd ? 'cmd' : 'out';
        main.append(div);
        if (!l.cmd) { put(div, l.out, marks, bad); continue; }
        const p = document.createElement('i'), s = document.createElement('span');
        p.textContent = (l.prompt || '$') + ' ';
        div.append(p, s);
        if (!l.typed) { s.textContent = l.cmd; continue; }
        for (let n = 2; ; n += 2) {
          if (mine !== run) return;
          s.textContent = l.cmd.slice(0, n);
          if (n >= l.cmd.length) break;
          await new Promise((r) => setTimeout(r, 45));
        }
      }
    };`);
}
