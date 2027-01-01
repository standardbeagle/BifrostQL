// A real coding-assistant session over an MCP server, and the page that shows it.
//
//   const session = await assistantSession({cwd, server: 'shop', url: `${host.url}/mcp`, headers, prompt});
//   stage.routes['/session'] = async () => ({body: sessionPage({title: 'Claude Code', sub: 'signed in as west'})});
//   await cf().evaluate((s) => window.session(s), session.steps);    // then window.step(n) shows the first n
//
// assistantSession runs Claude Code headless with that one server and no other
// tool (without `url`, with no server at all), and reads its own event stream: every step on the page is a call the
// model made, the answer the server gave, or a sentence the model wrote. The
// page shows them at the take's pace; nothing in it is written by hand. The
// login goes to the client in its environment, never in a file or an argument.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawn} from 'node:child_process';
import {escapeHtml} from './html.mjs';

// An answer that quotes the empty folder it runs in would put the recording machine's path in the picture: it is asked
// again, in a session of its own, and never edited.
export async function assistantSession(options) {
  for (let tries = 1; ; tries++) {
    const session = await oneSession(options);
    if (!session.steps.some((s) => s.t === 'say' && s.text.includes('/film-'))) return session;
    if (tries === 3) throw new Error('the assistant named its folder in three sessions out of three');
    console.log(`[assistant] session ${tries} named the folder it runs in; asking again`);
  }
}

async function oneSession({cwd, server, url, headers = {}, prompt, model = 'claude-sonnet-5-6', system, timeoutMs = 120000}) {
  fs.mkdirSync(cwd, {recursive: true});
  const token = (headers.Authorization || '').replace(/^Bearer /, '');
  const config = path.join(cwd, 'mcp.json');
  fs.writeFileSync(config, JSON.stringify({mcpServers: !url ? {} : {[server]: {type: 'http', url, ...(token ? {headers: {Authorization: 'Bearer ${SHOP_TOKEN}'}} : {})}}}, null, 2));
  const args = ['-p', '--model', model, '--setting-sources', '', '--strict-mcp-config', '--mcp-config', config, '--tools', '',
    ...(url ? ['--allowedTools', `mcp__${server}`] : []), '--output-format', 'stream-json', '--verbose', '--no-session-persistence',
    ...(system ? ['--append-system-prompt', system] : [])];
  // An empty folder outside the repository: the client tells the model where it runs, and must not name BifrostQL.
  // Its name can turn up in an answer on screen, so it is a plain one.
  const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'film-'));
  const nowhere = path.join(scratch, 'shop');
  fs.mkdirSync(nowhere);
  const child = spawn('claude', args, {cwd: nowhere, env: {...process.env, SHOP_TOKEN: token}, stdio: ['pipe', 'pipe', 'pipe']});
  const timer = setTimeout(() => child.kill('SIGTERM'), timeoutMs);
  let out = '', err = '';
  child.stdout.on('data', (c) => { out += c; });
  child.stderr.on('data', (c) => { err += c; });
  child.stdin.end(prompt);
  const code = await new Promise((resolve, reject) => { child.on('error', reject); child.on('close', resolve); });
  clearTimeout(timer);
  fs.rmSync(scratch, {recursive: true, force: true});
  const events = out.split('\n').filter((l) => l.startsWith('{')).map((l) => JSON.parse(l));
  const end = events.find((e) => e.type === 'result');
  if (code !== 0 || !end || end.is_error) throw new Error(`the assistant's session failed (exit ${code}): ${err.slice(-300) || end?.result || 'no result'}`);
  return {...readSession(events, {server, prompt}), model, ms: end.duration_ms, events};
}

// The stream's events as the page's steps:
//   {t: 'user', text} {t: 'call', tool, args} {t: 'answer', tool, data, error} {t: 'say', text}
// Blocks the page does not show (thinking, the client's own tool search) are left out.
// Calls made at the same time get their answers in any order: each answer goes right after its own call.
export function readSession(events, {server, prompt}) {
  const prefix = `mcp__${server}__`;
  const init = events.find((e) => e.type === 'system' && e.subtype === 'init');
  const steps = [{t: 'user', text: prompt}];
  const calls = new Map();
  for (const e of events) {
    for (const b of Array.isArray(e.message?.content) ? e.message.content : []) {
      if (e.type === 'assistant' && b.type === 'text' && b.text.trim()) steps.push({t: 'say', text: b.text.trim()});
      if (e.type === 'assistant' && b.type === 'tool_use' && b.name.startsWith(prefix)) {
        calls.set(b.id, {t: 'call', tool: b.name.slice(prefix.length), args: b.input});
        steps.push(calls.get(b.id));
      }
      if (e.type === 'user' && b.type === 'tool_result' && calls.has(b.tool_use_id)) {
        const text = typeof b.content === 'string' ? b.content : (b.content || []).map((c) => c.text ?? '').join('');
        let data = text; try { data = JSON.parse(text); } catch { /* an error answer is plain text */ }
        const call = calls.get(b.tool_use_id);
        steps.splice(steps.indexOf(call) + 1, 0, {t: 'answer', tool: call.tool, data, error: !!b.is_error});
      }
    }
  }
  return {steps, tools: (init?.tools || []).filter((t) => t.startsWith(prefix)).map((t) => t.slice(prefix.length)),
    server: init?.mcp_servers?.find((s) => s.name === server)?.status};
}

// The session page, for one session or two side by side (window.session(steps, i)).
// panes: [{title, sub, color, count}]; count shows how many calls have been made so far. window.step(n, i) shows the first n steps of pane i
// and scrolls the newest into view; window.hit([text...]) marks those words,
// window.hitSentence(text) one whole sentence.
export function sessionPage(...panes) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${escapeHtml(panes[0].title)}</title><style>
  *{box-sizing:border-box}
  body{margin:0;height:100vh;display:flex;gap:1px;background:#2a313c;color:#e6edf3;font:21px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  section{flex:1 1 0;min-width:0;display:flex;flex-direction:column;background:#0d1117}
  header{flex:none;display:flex;align-items:center;gap:14px;padding:14px 26px;background:#161b22;border-bottom:1px solid #2a313c;font-weight:800;font-size:22px}
  header i{font:600 18px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:var(--c,#8b949e)}
  header em{margin-left:auto;font:700 20px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#d2a8ff}
  .log{flex:1;overflow:hidden;padding:18px 26px 26px;display:flex;flex-direction:column;gap:14px}
  .s{flex:none;display:none}.s.on{display:block;animation:in .3s ease-out}.s.user.on{display:block}@keyframes in{from{opacity:0;transform:translateY(8px)}}
  .user{align-self:stretch;text-align:right}.user span{display:inline-block;max-width:86%;text-align:left;background:#1f6feb;color:#fff;border-radius:16px 16px 4px 16px;padding:12px 18px;font-size:24px;font-weight:600}
  .say{font-size:24px;white-space:pre-wrap}.say table{border-collapse:collapse;font-size:21px}.say td,.say th{text-align:left;padding:4px 20px 4px 0;border-bottom:1px solid #2a313c}
  .call,.answer{font:18px/1.45 'JetBrains Mono','DejaVu Sans Mono',monospace;border-left:4px solid #d2a8ff;padding:4px 0 4px 16px;white-space:pre-wrap;word-break:break-word}
  .call b{color:#d2a8ff}.call{color:#a5d6ff}.answer{border-color:#3fb950;color:#c9d1d9}.answer.err{border-color:#ff7b72;color:#ffa198}
  pre{margin:0;white-space:pre-wrap;padding:12px 16px;border-radius:8px;background:#161b22;color:#a5d6ff;font:18px/1.45 'JetBrains Mono','DejaVu Sans Mono',monospace}code{font-family:'JetBrains Mono','DejaVu Sans Mono',monospace;color:#a5d6ff}
  .user{position:sticky;top:-18px;z-index:1;background:#0d1117;padding:14px 0 10px;box-shadow:-30px 0 0 #0d1117}
  /* half a frame: a wide table must fit */
  @media (max-width:700px){.say{font-size:21px}.say table{font-size:17px}.say td,.say th{padding:3px 10px 3px 0}}
  mark{background:rgba(63,185,80,.25);color:inherit;outline:2px solid #3fb950;border-radius:4px}
</style></head><body>${panes.map((p) => `<section style="--c:${p.color || '#8b949e'}"><header>${escapeHtml(p.title)}<i>${escapeHtml(p.sub || '')}</i>${p.count ? '<em></em>' : ''}</header><div class="log"></div></section>`).join('')}
<script>
  const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const flat = (v) => JSON.stringify(v).replace(/([:,])(?=["\\d\\[{tfn-])/g, '$1 ');
  // An answer's rows, groups or matches one per line; anything else on one line.
  const answer = (d) => {
    if (typeof d === 'string') return d;
    const list = Object.entries(d).find(([, v]) => Array.isArray(v) && v.length && typeof v[0] === 'object');
    // The schema overview reads as the tables it lists: name, columns, then the keys that lead to other tables.
    if (list && list[1].every((t) => t.name && Array.isArray(t.columns))) return list[1].map((t) => t.name.padEnd(14) + t.columns.join(', ') + t.references.map((r) => '\\n' + ' '.repeat(14) + r).join('')).join('\\n');
    return list ? list[1].map(flat).join('\\n') : flat(d);
  };
  // The few marks a model's answer uses: bold, code, code blocks, lists and tables.
  const md = (t) => {
    const inline = (s) => esc(s).replace(/&lt;br *\\/?&gt;/g, '<br>').replace(/\\*\\*(.+?)\\*\\*/g, '<b>$1</b>').replace(/\`(.+?)\`/g, '<code>$1</code>');
    const rows = (b) => b.filter((l) => !/^\\|[\\s:|-]+\\|$/.test(l)).map((l, i) => '<tr>' + l.slice(1, -1).split('|').map((c) => (i ? '<td>' : '<th>') + inline(c.trim()) + (i ? '</td>' : '</th>')).join('') + '</tr>').join('');
    const out = []; let table = [];
    for (const l of [...t.split('\\n'), '']) { if (/^\\|.*\\|$/.test(l.trim())) { table.push(l.trim()); continue; } if (table.length) { out.push('<table>' + rows(table) + '</table>'); table = []; } out.push(inline(l.replace(/^#+ /, '').replace(/^[-*] /, '• '))); }
    return out.join('\\n').trim();
  };
  const text = (t) => t.split(/^\`\`\`\\w*\\n([^]*?)\\n\`\`\`$/m).map((p, i) => i % 2 ? '<pre>' + esc(p) + '</pre>' : md(p)).filter(Boolean).join('\\n');
  const html = (s) => s.t === 'user' ? '<span>' + esc(s.text) + '</span>' : s.t === 'say' ? text(s.text) : s.t === 'call' ? '<b>' + esc(s.tool) + '</b> ' + esc(flat(s.args)) : esc(answer(s.data));
  const log = (i) => document.querySelectorAll('.log')[i];
  window.session = (steps, i = 0) => { log(i).innerHTML = steps.map((s) => '<div class="s ' + s.t + (s.error ? ' err' : '') + '">' + html(s) + '</div>').join(''); };
  // Steps before \`from\` leave the page (the question stays), so a long answer has room.
  window.step = (n, i = 0, from = 0) => {
    const l = log(i), all = l.querySelectorAll('.s');
    all.forEach((e, k) => e.classList.toggle('on', k < n && (k === 0 || k >= from)));
    const made = l.parentElement.querySelector('header em'), calls = [...all].filter((e, k) => k < n && e.classList.contains('call')).length;
    if (made) made.textContent = calls ? calls + (calls === 1 ? ' call' : ' calls') : '';
    // The question stays in sight; under it the newest step's end, or its start when it is taller than the room left.
    const last = all[n - 1], q = all[0] === last ? 0 : all[0].offsetHeight;
    l.scrollTo({top: last.offsetHeight > l.clientHeight - q - 26 ? last.offsetTop - l.offsetTop - q : l.scrollHeight, behavior: from && from === n - 1 ? 'instant' : 'smooth'}); // one step alone: a fresh picture, not a scroll
  };
  window.hit = (words, i = 0) => {
    const walk = document.createTreeWalker(log(i), NodeFilter.SHOW_TEXT); let count = 0; const nodes = [];
    while (walk.nextNode()) if (walk.currentNode.parentElement.closest('.s.on')) nodes.push(walk.currentNode);
    // Every word once per text, from its end to its start, so that marking one leaves the others' places alone.
    for (const n of nodes) { let end = Infinity; for (const [k, len] of words.map((w) => [n.data.indexOf(w), w.trimEnd().length]).filter(([k]) => k >= 0).sort((a, b) => b[0] - a[0])) {
      if (k + len > end) continue; const r = document.createRange(); r.setStart(n, k); r.setEnd(n, k + len); r.surroundContents(document.createElement('mark')); end = k; count++; } }
    return count;
  };
  // Marks one whole sentence, also when bold or code splits it into several texts. false: not on screen, or half inside another element.
  window.hitSentence = (text, i = 0) => {
    const walk = document.createTreeWalker(log(i), NodeFilter.SHOW_TEXT); let all = ''; const at = [];
    while (walk.nextNode()) if (walk.currentNode.parentElement.closest('.s.on')) { at.push([walk.currentNode, all.length]); all += walk.currentNode.data; }
    const from = all.indexOf(text), to = from + text.length; if (from < 0) return false;
    const [a, a0] = at.findLast(([, k]) => k <= from), [b, b0] = at.findLast(([, k]) => k < to);
    const r = document.createRange(); r.setStart(a, from - a0); r.setEnd(b, to - b0);
    try { r.surroundContents(document.createElement('mark')); return true; } catch { return false; }
  };
</script></body></html>`;
}
