// Four clients of one database, a pane each. window.show('psql') gives one pane
// the whole page, window.show() all four; window.put(door, {cmd, out}) prints a
// command and what it answered; window.who(login) names the signed-in login.
// The text comes from the take, which gets it from the real clients.
const DOORS = [
  ['graphql', 'GraphQL', 'the web app', ''],
  ['psql', 'psql', 'the analyst', 'bifrost=> '],
  ['redis', 'redis-cli', 'the old service', ''],
  ['odata', 'OData', 'the bookkeeper', '$ '],
];

// redis: the address in redis-cli's prompt.
export function doorsPage({redis}) {
  const pane = ([id, name, who, prompt]) => `<section id="${id}" data-prompt="${prompt}"><header><b>${name}</b><span>${who}</span><em></em></header><pre></pre></section>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:15px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  main{display:grid;grid-template:1fr 1fr/1fr 1fr;gap:10px;height:100%;padding:10px;box-sizing:border-box}
  section{min-width:0;min-height:0;display:flex;flex-direction:column;border:1px solid #2a313c;border-radius:10px;background:#0d1117;overflow:hidden}
  header{display:flex;align-items:baseline;gap:12px;padding:9px 16px;background:#161b22;border-bottom:1px solid #2a313c}
  header b{font-size:18px;font-weight:800}header span{color:#8b949e;font-weight:600}
  header em{margin-left:auto;font:700 15px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#79c0ff}
  pre{margin:0;padding:12px 16px;font:20px/1.28 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace;white-space:pre-wrap;overflow-wrap:anywhere}
  pre i{font-style:normal;color:#3fb950}pre b{font-weight:600;color:#d2a8ff}pre u{text-decoration:none;color:#c9d1d9}
  pre mark{background:rgba(63,185,80,.22);color:#7ee787;border-radius:4px;outline:2px solid #3fb950}
  main.one{grid-template:1fr/1fr}main.one section:not(.on){display:none}main.one pre{font-size:32px;line-height:1.4;padding:24px 30px}
  @media (max-width:900px){main.one pre{font-size:25px;padding:20px 24px}}
  main.one #graphql pre{display:grid;grid-template-columns:485px 1fr;gap:16px;font-size:21px;line-height:1.42}
</style></head><body><main id="m">${DOORS.map((d) => pane(d[0] === 'redis' ? [...d.slice(0, 3), `${redis}> `] : d)).join('')}</main><script>
  const m = document.getElementById('m');
  const span = (tag, text) => { const e = document.createElement(tag); e.textContent = text; return e; };
  window.show = (id) => { m.classList.toggle('one', !!id); for (const s of m.children) s.classList.toggle('on', s.id === id); };
  window.who = (login) => m.querySelectorAll('em').forEach((e) => { e.textContent = 'signed in as ' + login; });
  // shell: the line that started the client, above its first command. hit: the
  // words of the answer to mark.
  window.put = (id, {shell, cmd, out = '', hit = []}) => {
    const s = document.getElementById(id), pre = s.querySelector('pre');
    const ask = document.createElement('div'), answer = document.createElement('div');
    if (shell) ask.append(span('i', '$ '), span('b', shell), document.createElement('br'));
    if (cmd !== undefined) ask.append(span('i', s.dataset.prompt), span('b', cmd));
    for (let rest = out; rest;) {
      const next = [].concat(hit).map((w) => [rest.indexOf(w), w]).filter(([i]) => i >= 0).sort((a, b) => a[0] - b[0])[0];
      if (!next) { answer.append(span('u', rest)); break; }
      answer.append(span('u', rest.slice(0, next[0])), span('mark', next[1]));
      rest = rest.slice(next[0] + next[1].length);
    }
    pre.replaceChildren(ask, answer);
  };
</script></body></html>`;
}
