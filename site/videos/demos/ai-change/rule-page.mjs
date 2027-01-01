// The orders rules of the host's appsettings.json, one entry each so that each can
// light up by itself and the file stays valid JSON, beside what they let Claude propose.
//   window.rule(i)   lights rule i
//   window.may()     marks the three kinds of change, the allowed ones in green
import {escapeHtml} from '../../stage/html.mjs';

export const OPERATIONS = ['insert', 'update', 'delete'];
// The same entries as the host gets them.
export const metadataLines = (table, rules) => rules.map((r) => `${table} { ${r} }`);

export function rulePage(table, rules, allowed) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Settings</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:24px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  main{display:grid;grid-template-columns:1.7fr 1fr;gap:30px;height:100%;padding:28px 34px;box-sizing:border-box}
  h2{margin:0 0 16px;font-size:24px;color:#9aa4b0}
  .file{font:600 21px/1.9 'JetBrains Mono','DejaVu Sans Mono',monospace;white-space:pre;border:2px solid #2f3947;border-radius:12px;background:#0d1117;padding:22px 24px;height:calc(100% - 50px);box-sizing:border-box;color:#8b949e}
  .r{display:inline-block;color:#a5d6ff;margin:0 0 0 40px;padding:1px 10px;border-radius:6px;transition:background .3s,color .3s}.r.on{color:#7ee787;background:#12361f}
  .op{border:2px solid #2f3947;border-radius:12px;background:#0d1117;padding:18px 24px;margin-bottom:18px;font-weight:700;font-size:28px;display:flex;justify-content:space-between;color:#c9d1d9;transition:border-color .4s,color .4s}.op span+span{opacity:0;transition:opacity .4s}.op.on span+span{opacity:1}
  .op.on.yes{border-color:#3fb950;color:#7ee787}.op.on.no{color:#6e7681;text-decoration:line-through}
</style></head><body><main><div><h2>appsettings.json, the BifrostQL host</h2><div class="file">"BifrostQL": {
  "Metadata": [
${metadataLines(table, rules).map((r, i) => `<span class="r" data-i="${i}">${escapeHtml(JSON.stringify(r))}</span>${i < rules.length - 1 ? ',' : ''}`).join('\n')}
  ]
}</div></div>
<div><h2>Claude can propose</h2>${OPERATIONS.map((o) => `<div class="op ${allowed.includes(o) ? 'yes' : 'no'}"><span>${o}</span><span>${allowed.includes(o) ? '✓' : '✕'}</span></div>`).join('')}</div></main>
<script>window.rule = (i) => document.querySelector('.r[data-i="' + i + '"]').classList.add('on');
window.may = () => document.querySelectorAll('.op').forEach((e, k) => setTimeout(() => e.classList.add('on'), k * 300));</script></body></html>`;
}
