// The host's appsettings.json on the left, the tools Claude is offered on the
// right. groups: [{table, has: [rule], adds: [rule], tools: [{name, says}]}].
// window.line(i) shows a table's line with what it already has, window.rule(i)
// adds its connector, window.tools(i) shows the tools that makes. A group's
// `also` names the other tools its line brings.
import {escapeHtml} from '../../stage/html.mjs';

// The same line as the host gets it.
export const metadataLine = (g) => `${g.table} { ${[...g.has, ...g.adds].join('; ')} }`;

export function toolsPage(groups) {
  const more = (g) => escapeHtml(`${' '}${g.adds.join('; ')}`);
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Tools</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:24px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  main{display:grid;grid-template-columns:1.12fr 1fr;gap:30px;height:100%;padding:28px 34px;box-sizing:border-box}
  h2{margin:0 0 16px;font-size:24px;color:#9aa4b0}
  .file{font:600 25px/1.5 'JetBrains Mono','DejaVu Sans Mono',monospace;white-space:pre;border:2px solid #2f3947;border-radius:12px;background:#0d1117;padding:20px 22px;height:calc(100% - 50px);box-sizing:border-box;color:#8b949e}
  .line{color:#a5d6ff;white-space:normal;margin:6px 0 6px 50px;display:none}.line.on{display:block;animation:in .4s}@keyframes in{from{opacity:0}}
  .comma{visibility:hidden}.comma.on{visibility:visible}.also{opacity:0;transition:opacity .4s;margin:-4px 0 18px;font-size:20px;color:#9aa4b0}.also.on{opacity:1}
  .add{display:none}.add.on{display:inline;color:#7ee787;background:#12361f;box-shadow:0 0 0 4px #12361f;animation:in .5s}
  .tool{border:2px solid #7a5af8;border-radius:12px;background:#0d1117;padding:18px 22px;margin-bottom:18px;opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}.tool.on{opacity:1;transform:none}
  .tool b{color:#d2a8ff;font:700 27px/1.4 'JetBrains Mono','DejaVu Sans Mono',monospace}.tool span{display:block;font-size:23px;font-weight:600;color:#c9d1d9;margin-top:4px}
</style></head><body><main><div><h2>appsettings.json</h2><div class="file">"BifrostQL": {
  "Metadata": [
${groups.map((g, i) => `<div class="line" data-i="${i}">"${escapeHtml(`${g.table} { ${g.has.join('; ')}${g.has.length ? ';' : ''}`)}<span class="add">${more(g)}</span> }"${groups[i + 1] ? `<span class="comma" data-i="${i + 1}">,</span>` : ''}</div>`).join('')}  ]
}</div></div>
<div><h2>tools Claude gets</h2>${groups.map((g, i) => g.tools.map((t) => `<div class="tool" data-i="${i}"><b>${escapeHtml(t.name)}</b><span>${escapeHtml(t.says)}</span></div>`).join('') + (g.also ? `<div class="also" data-i="${i}">${escapeHtml(g.also)}</div>` : '')).join('')}</div></main>
<script>const on = (sel) => document.querySelectorAll(sel).forEach((e, k) => setTimeout(() => e.classList.add('on'), k * 350));
window.line = (i) => { on('.line[data-i="' + i + '"]'); on('.comma[data-i="' + i + '"]'); };
window.rule = (i) => on('.line[data-i="' + i + '"] .add');
window.tools = (i) => on('.tool[data-i="' + i + '"],.also[data-i="' + i + '"]');</script></body></html>`;
}
