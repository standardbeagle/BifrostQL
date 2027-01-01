// A page of panes in large type, one per client or server, for a take that
// prints what it really ran and what came back.
//
//   panesPage({title, panes: [{id, name, sub}], grid: 'CSS grid-template', size: 24})
//
//   window.put(id, [{p: 'prompt> ', s: 'command', hit: 'words'}, {out: 'text', hit}])
//       fills a pane; a multi-line `out` is one line each. `hit` marks words.
//   window.lit(id, [line, ...], 'ok'|'bad'|'key')   lights those lines, by index
//   window.sub(id, text)                            the pane's small print
//   window.overflow()                               the panes whose text is cut off
import {escapeHtml as esc} from '../../stage/html.mjs';

export function panesPage({title, panes, grid = '1fr/1fr', size = 24, extra = {}, css = ''}) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  main{display:grid;grid-template:${grid};gap:14px;height:100%;padding:14px;box-sizing:border-box}
  section{min-width:0;min-height:0;display:flex;flex-direction:column;border:1px solid #2a313c;border-radius:12px;background:#0d1117;overflow:hidden}
  header{flex:none;display:flex;align-items:baseline;gap:14px;padding:8px 20px;background:#161b22;border-bottom:1px solid #2a313c;color:#9aa4b0;font-weight:600;font-size:22px;white-space:nowrap}
  header b{color:#e6edf3;font-size:24px}
  .body{flex:1;min-height:0;overflow:hidden;padding:12px 14px;font:${size}px/1.42 'JetBrains Mono','DejaVu Sans Mono',ui-monospace,monospace}
  .l{white-space:pre-wrap;overflow-wrap:anywhere;padding:0 8px;border-left:4px solid transparent;border-radius:4px;transition:background .3s,border-color .3s}
  .l i{font-style:normal;color:#3fb950}.l.cmd{color:#fff}.l.out{color:#c9d1d9}
  .l.ok{background:rgba(63,185,80,.2);border-color:#3fb950}.l.bad{background:rgba(248,81,73,.18);border-color:#f85149}.l.key{background:rgba(88,166,255,.18);border-color:#58a6ff}
  mark{background:rgba(63,185,80,.25);color:#7ee787;border-radius:5px;box-shadow:0 0 0 2px #3fb950}
  .l.bad mark{background:rgba(248,81,73,.25);color:#ff7b72;box-shadow:0 0 0 2px #f85149}
  ${css}</style></head><body><main>${panes.map(({id, name, sub = ''}) =>
    `<section id="${id}"><header><b>${esc(name)}</b><span>${esc(sub)}</span></header><div class="body">${extra[id] || ''}</div></section>`).join('')}</main><script>
  const body = (id) => document.querySelector('#' + id + ' .body');
  const text = (el, s, hit) => {
    const i = hit ? s.indexOf(hit) : -1;
    if (i < 0) { el.append(s); return; }
    const m = document.createElement('mark'); m.textContent = hit;
    el.append(s.slice(0, i), m, s.slice(i + hit.length));
  };
  window.put = (id, lines) => {
    body(id).replaceChildren(...lines.flatMap((l) => (l.out !== undefined ? l.out.split('\\n').map((s) => ({s, hit: l.hit, out: true})) : [l])).map((l) => {
      const e = document.createElement('div');
      e.className = 'l ' + (l.out ? 'out' : 'cmd');
      if (l.p) { const p = document.createElement('i'); p.textContent = l.p; e.append(p); }
      text(e, l.s || ' ', l.hit);
      return e;
    }));
  };
  window.lit = (id, lines = [], cls = 'ok') => body(id).querySelectorAll('.l').forEach((e, i) => {
    e.classList.remove('ok', 'bad', 'key');
    if (lines.includes(i)) e.classList.add(cls);
  });
  window.sub = (id, s) => { document.querySelector('#' + id + ' header span').textContent = s; };
  window.overflow = () => [...document.querySelectorAll('section')].filter((s) => {
    const b = s.querySelector('.body'), h = s.querySelector('header');
    return b.scrollHeight > b.clientHeight + 1 || b.scrollWidth > b.clientWidth + 1 || h.scrollWidth > h.clientWidth + 1;
  }).map((s) => s.id);
</script></body></html>`;
}
