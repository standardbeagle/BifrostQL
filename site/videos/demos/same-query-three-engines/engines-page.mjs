// Three panes, one per database: window.panes([{name, sub, html}], request) fills
// them, and `request` (a GraphQL document) adds a column on the left with a Send
// button, which counts its clicks in window.sent. window.reveal(k) shows pane k,
// window.fill(k, {sub, html}) writes into it, window.mark(group) lights the spans
// of a group, window.answer(k) shows pane k's `.later` part, window.verdict(text)
// writes the strip under the panes. The request starts wide; window.compact()
// makes room for the answers.
export const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
// SQL as it is, with the parts the engines write differently wrapped for mark().
export const sqlHtml = (sql) => esc(sql)
  .replace(/(\[\w+\]|"\w+"|`\w+`)/g, '<i data-g="quotes">$1</i>')
  .replace(/(OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY|LIMIT 10)/, '<i data-g="limit">$1</i>');
export function enginesPage() {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Three databases</title><style>
  *{box-sizing:border-box}html,body{margin:0;height:100%;background:#0d1117;color:#e6edf3;overflow:hidden;font:17px/1.45 Inter,'Segoe UI',system-ui,sans-serif}
  body{display:flex;flex-direction:column}
  main{flex:1;min-height:0;display:grid;grid-template-columns:repeat(3,1fr)}main.ask{grid-template-columns:420px repeat(3,1fr);transition:grid-template-columns .6s}main.ask.wide{grid-template-columns:640px repeat(3,1fr)}
  aside{background:#161b22;border-right:2px solid #2a313c;padding:16px 18px}aside pre{color:#d2a8ff;font-size:15px!important;line-height:1.55!important;margin:12px 0 16px!important;transition:font-size .6s}.wide aside pre{font-size:21px!important;line-height:1.45!important}
  aside header{display:flex;justify-content:space-between;align-items:center}
  aside button{border:0;border-radius:10px;background:#238636;color:#fff;font:800 21px Inter,'Segoe UI',system-ui,sans-serif;padding:10px 38px}
  section{min-width:0;padding:16px 18px;opacity:0;transition:opacity .35s}section.on{opacity:1}section+section{border-left:2px solid #2a313c}
  h1{margin:0;font-size:28px;color:#ff9d8a}section[data-k="1"] h1{color:#79c0ff}section[data-k="2"] h1{color:#ffc46b}aside h1{color:#e6edf3}
  p{margin:2px 0 14px;color:#9aa4b0;font-weight:600;min-height:25px}
  pre{margin:0;font:20px/1.75 'JetBrains Mono','DejaVu Sans Mono',monospace;white-space:pre-wrap;overflow-wrap:anywhere}
  pre.big{font-size:27px}pre.small{font-size:17px;line-height:1.65}pre.raw{font-size:12.5px;line-height:1.5;color:#9aa4b0;margin-top:12px}.later{opacity:0;transition:opacity .3s}.later.on{opacity:1}
  pre i{font-style:normal;border-radius:4px;transition:background .25s,color .25s}pre i.hot{background:#9e6a03;color:#fff}
  .rest{color:#8b949e;margin-top:20px;padding-top:14px;border-top:2px solid #2a313c}
  .rest.started{color:#7ee787;font:600 16px/1.6 'JetBrains Mono','DejaVu Sans Mono',monospace}
  .row{background:#1c2430;border-radius:12px;padding:8px 12px;margin-bottom:8px}.row b{display:block;font-size:18px}.row span{color:#b6c0cb;font-size:15.5px}
  .none,.found{margin-top:16px;font-weight:800;font-size:38px;color:#ffb4a9}.found{color:#7ee787}
  .ask2{margin-top:52px}
  footer{min-height:68px;padding:14px 18px;border-top:2px solid #2a313c;background:#161b22;font-weight:800;font-size:25px;color:#3fb950;opacity:0;transition:opacity .3s}footer.on{opacity:1}
  footer small{color:#b6c0cb;font-size:16px;font-weight:600;margin-left:14px}
</style></head><body><main></main><footer></footer><script>
  const pane = (k) => document.querySelectorAll('section')[k];
  window.sent = 0;
  window.panes = (list, request) => {
    const m = document.querySelector('main'); m.className = request ? 'ask wide' : '';
    m.innerHTML = (request ? '<aside><header><h1>One request</h1><button>Send</button></header><pre></pre></aside>' : '') + list.map((p, k) => '<section data-k="' + k + '"><h1>' + p.name + '</h1><p>' + p.sub + '</p><div>' + (p.html || '') + '</div></section>').join('');
    if (request) { m.querySelector('aside pre').textContent = request; m.querySelector('button').onclick = () => { window.sent++; }; }
    document.querySelector('footer').className = '';
  };
  window.compact = () => { document.querySelector('main').classList.remove('wide'); };
  window.reveal = (k) => { pane(k).classList.add('on'); };
  window.fill = (k, {sub, html}) => { pane(k).querySelector('p').textContent = sub; pane(k).querySelector('div').innerHTML = html; };
  window.answer = (k, n = 0) => { pane(k).querySelectorAll('.later')[n].classList.add('on'); };
  window.mark = (g) => { document.querySelectorAll('pre i').forEach((e) => e.classList.toggle('hot', e.dataset.g === g)); };
  window.verdict = (text, small = '') => { const f = document.querySelector('footer'); f.textContent = text; const s = document.createElement('small'); s.textContent = small; f.append(s); f.className = 'on'; };
</script></body></html>`;
}
