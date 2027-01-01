// The shop's own web app, as the chat films show it: the orders page a person
// works in, and beside it the chat panel. Its data comes from the take, which
// reads it from the host as that person.
//
//   stage.routes['/app'] = async () => ({body: shopAppPage({name: 'Wes', region: 'west', color})});
//   window.orders(rows, title)   the grid
//   window.fact(title, rows)     a card under the grid: what a check off camera read
//   window.openChat()            the panel slides in
//   await window.type(q, ms)     the question typed into the box, then sent
//   await window.play(events, {ms, words})   a turn's events: tools for `ms`, then the answer for `words`
//   await window.why(text, ms)  the reason for a declined card, typed
//   window.hit([text...])        marks words in the newest answer
import {escapeHtml} from './html.mjs';

export function shopAppPage(person) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  *{box-sizing:border-box}
  body{margin:0;height:100vh;display:flex;flex-direction:column;background:#eef1f4;color:#17202b;font:21px/1.4 Inter,'Segoe UI',system-ui,sans-serif;overflow:hidden}
  header{flex:none;display:flex;align-items:center;justify-content:space-between;padding:14px 28px;background:#17324d;color:#fff;font-weight:800;font-size:24px}
  header span{font-size:19px;font-weight:600;border:2px solid var(--c);color:var(--c);border-radius:999px;padding:3px 16px}
  main{flex:1;min-height:0;display:flex}
  .page{flex:1;min-width:0;padding:26px 28px}h1{margin:0 0 16px;font-size:27px}
  .page table{width:100%;border-collapse:collapse;background:#fff;border-radius:12px;overflow:hidden;box-shadow:0 1px 3px rgba(0,0,0,.14)}
  .page td,.page th{text-align:left;padding:15px 20px;border-bottom:1px solid #e4e8ec;font-size:22px}.page th{color:#5b6776;font-size:18px}
  td i{font-style:normal;border-radius:999px;padding:3px 14px;background:#dbe9ff;color:#174ea6;font-weight:700}tr.point td{background:#fff4cf;transition:background .3s}td i.open{background:#fff0cc;color:#8a5a00}
  .fact{margin-top:26px;border:3px solid #1a7f37;border-radius:12px;background:#fff;padding:14px 20px;font-size:21px;opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}.fact.on{opacity:1;transform:none}.fact b{display:block;color:#1a7f37}
  .chat{flex:none;width:0;display:flex;flex-direction:column;background:#fff;border-left:1px solid #cfd6dd;transition:width .5s ease;overflow:hidden}
  .chat.on{width:60%}.chat>*{min-width:560px}
  .chat h2{flex:none;margin:0;padding:15px 24px;font-size:21px;border-bottom:1px solid #e4e8ec}
  .log{flex:1;overflow:hidden;padding:20px 24px;display:flex;flex-direction:column;gap:13px}
  .log>*{flex:none;animation:in .28s ease-out}@keyframes in{from{opacity:0;transform:translateY(8px)}}
  .q{align-self:stretch;text-align:right}.q span{display:inline-block;max-width:88%;text-align:left;background:#17324d;color:#fff;border-radius:16px 16px 4px 16px;padding:11px 18px;font-weight:600}
  .q.now{position:sticky;top:-20px;z-index:1;background:#fff;padding:12px 0 8px;margin:-12px 0 -8px}
  .a{background:#eef1f4;border-radius:16px 16px 16px 4px;padding:13px 18px;white-space:pre-wrap;font-size:22px}
  .a table{border-collapse:collapse;font-size:19px}.a td,.a th{text-align:left;padding:4px 14px 4px 0;border-bottom:1px solid #cfd6dd}
  .t{font:17px/1.4 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#5b6776;border-left:4px solid #7a5af8;padding:2px 0 2px 13px;overflow-wrap:anywhere}.t b{color:#5b3fd6}
  .t em{font-style:normal;display:block;color:#1a7f37}
  .t .row{white-space:nowrap;overflow:hidden;text-overflow:ellipsis;font-size:18px}.t i{font-style:normal;color:#7b8794}
  .m{display:flex;gap:14px}.m figure{margin:0;border:1px solid #cfd6dd;border-radius:12px;overflow:hidden}.m img{display:block;width:230px}.m figcaption{padding:8px 12px;font-weight:700;font-size:19px}
  .p{border:3px solid #d29922;border-radius:14px;padding:16px 20px;background:#fffaf0}.p b{display:block;font-size:22px;margin-bottom:10px}
  .p table{border-collapse:collapse;font:600 20px 'JetBrains Mono','DejaVu Sans Mono',monospace;margin-bottom:14px}.p td,.p th{text-align:left;padding:5px 24px 5px 0}.p th{color:#5b6776}
  .p button{font:700 20px Inter,'Segoe UI',system-ui,sans-serif;border-radius:9px;border:2px solid #17324d;background:#fff;color:#17324d;padding:9px 24px;margin-right:12px}.p button.yes{background:#1a7f37;border-color:#1a7f37;color:#fff}.p button.down{transform:scale(.95);filter:brightness(.85)}
  .p.done button{display:none}.p .r{font-weight:700}
  .ask{flex:none;display:flex;gap:12px;padding:16px 24px;border-top:1px solid #e4e8ec}.ask div{flex:1;border:2px solid #b7c0ca;border-radius:12px;padding:10px 16px;min-height:52px}.ask div:empty::before{content:'Ask about the shop';color:#8b949e}
  .ask button{border:0;border-radius:12px;background:#17324d;color:#fff;font:700 20px Inter,'Segoe UI',system-ui,sans-serif;padding:0 26px}
  mark{background:#c6f0cf;color:inherit;border-radius:4px;box-shadow:0 0 0 2px #1a7f37}
</style></head><body style="--c:${person.color}"><header>Shop<span>${escapeHtml(person.name)} · ${escapeHtml(person.region)}</span></header>
<main><div class="page"><h1>Orders</h1><table><thead></thead><tbody></tbody></table><div class="fact"></div></div>
<div class="chat"><h2>Ask the shop</h2><div class="log"></div><div class="ask"><div id="box"></div><button>Send</button></div></div></main>
<script>
  const $ = (s) => document.querySelector(s), log = $('.log'), wait = (ms) => new Promise((r) => setTimeout(r, ms));
  const esc = (s) => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const add = (cls, html) => { const e = document.createElement('div'); e.className = cls; e.innerHTML = html; log.append(e); down(); return e; };
  const down = () => log.scrollTo({top: log.scrollHeight});
  const cut = (s, n) => s.length > n ? s.slice(0, n - 1) + '…' : s;
  // Bold, code, lists and tables: the marks a model's answer uses.
  // A picture stands above the answer already, so its mark is left out, also while it is half written.
  const md = (t) => {
    t = t.replace(/!\\[[^\\]]*(\\]\\([^)]*\\)?|\\])?/g, '');
    const inline = (s) => esc(s).replace(/&lt;br *\\/?&gt;/g, '<br>').replace(/\\*\\*(.+?)\\*\\*/g, '<b>$1</b>').replace(/\`(.+?)\`/g, '<code>$1</code>');
    const out = []; let table = [];
    for (const l of [...t.split('\\n'), '']) {
      if (/^\\|.*\\|$/.test(l.trim())) { table.push(l.trim()); continue; }
      if (table.length) { out.push('<table>' + table.filter((r) => !/^\\|[\\s:|-]+\\|$/.test(r)).map((r, i) => '<tr>' + r.slice(1, -1).split('|').map((c) => (i ? '<td>' : '<th>') + inline(c.trim())).join('') + '</tr>').join('') + '</table>'); table = []; }
      out.push(inline(l.replace(/^#+ /, '').replace(/^[-*] /, '• ')));
    }
    return out.join('\\n').trim();
  };
  window.fact = (title, rows) => { $('.fact').innerHTML = '<b>' + esc(title) + '</b>' + rows.map((x) => '<div>' + esc(x) + '</div>').join(''); $('.fact').classList.add('on'); };
  window.orders = (rows, title = 'Orders') => {
    $('.page h1').textContent = title;
    const cols = Object.keys(rows[0]);
    $('.page thead').innerHTML = '<tr>' + cols.map((c) => '<th>' + esc(c)).join('') + '</tr>';
    $('.page tbody').innerHTML = rows.map((r) => '<tr>' + cols.map((c) => '<td>' + (c === 'status' ? '<i class="' + esc(r[c]) + '">' + esc(r[c]) + '</i>' : esc(r[c]))).join('') + '</tr>').join('');
  };
  // Marks one order's row in the list; the next window.orders draws it plain again.
  window.point = (id) => document.querySelectorAll('.page tbody tr').forEach((r) => r.classList.toggle('point', r.cells[0].textContent === String(id)));
  window.openChat = () => $('.chat').classList.add('on');
  // The lookups so far become one line, so the questions and answers around them stay in sight.
  window.fold = () => { const t = [...document.querySelectorAll('.t:not(.folded)')]; if (!t.length) return; const names = [...new Set(t.map((x) => x.querySelector('b').textContent))];
    t[0].className = 't folded'; t[0].innerHTML = '<b>' + names.map(esc).join('</b>, <b>') + '</b>'; t.slice(1).forEach((x) => x.remove()); down(); };
  window.clearChat = () => { log.innerHTML = ''; };
  window.type = async (text, ms) => {
    for (let i = 1; i <= text.length; i++) { $('#box').textContent = text.slice(0, i); await wait(ms / text.length); }
    await wait(250); $('#box').textContent = ''; document.querySelector('.q.now')?.classList.remove('now'); add('q now', '<span>' + esc(text) + '</span>');
  };
  // What a lookup returned, one line per row: its values by name. The server cuts a long result short, so the
  // last row may be missing and says so; anything that isn't rows stands as it came.
  const result = (s) => {
    const rows = s.startsWith('{"rows":[') ? [...s.slice(8).matchAll(/\\{[^{}]*\\}/g)].map((m) => JSON.parse(m[0])) : [];
    // Written again when it is whole, so an apostrophe reads as one and not as its escape.
    if (!rows.length) { try { s = JSON.stringify(JSON.parse(s)); } catch { /* cut short by the server: as it came */ } return '<em>' + esc(cut(s, 120)) + '</em>'; }
    return rows.slice(0, 3).map((r) => '<em class="row">' + Object.entries(r).map(([k, v]) => '<i>' + esc(k) + '</i> ' + esc(v)).join('&ensp;') + '</em>').join('') + (rows.length > 3 || !s.endsWith('}') ? '<em>…</em>' : '');
  };
  // Calls still waiting for their result: two may run at once, and one waits while its card is open.
  const open = [];
  // Resolves when the turn is on the page; with \`stopAt\` it stops before that event and returns its index.
  window.play = async (events, {ms = 3000, words = 1500, from = 0, stopAt} = {}) => {
    const quiet = events.filter((e) => ['tool', 'media', 'confirmation-resolved'].includes(e.type)).length || 1;
    for (let i = from; i < events.length; i++) {
      const e = events[i];
      if (stopAt && e.type === stopAt) return i;
      if (e.type === 'tool' && e.phase === 'call') open.push({name: e.name, el: add('t', '<b>' + esc(e.name) + '</b> ' + esc(cut(e.summary || '', 170)))});
      if (e.type === 'tool' && e.phase === 'result') { const k = open.findIndex((c) => c.name === e.name); if (k < 0) throw new Error('no call waits for a result from ' + e.name); open.splice(k, 1)[0].el.insertAdjacentHTML('beforeend', result(e.summary || '')); down(); }
      if (e.type === 'media') add('m', e.items.map((x) => '<figure><img src="' + x.src + '"><figcaption>' + esc(x.caption) + '</figcaption></figure>').join(''));
      if (e.type === 'confirmation') { const cols = [...new Set(e.rows.flatMap(Object.keys))];
        add('p', '<b>' + esc(e.summary) + '</b><table><tr>' + cols.map((c) => '<th>' + esc(c)).join('') + '</tr>' + e.rows.map((r) => '<tr>' + cols.map((c) => '<td>' + esc(r[c])).join('') + '</tr>').join('') + '</table><button class="yes">Approve</button><button class="no">Decline</button><span class="r"></span>'); }
      if (e.type === 'confirmation-resolved') { const p = [...document.querySelectorAll('.p')].pop(); p.classList.add('done'); p.querySelector('.r').textContent = e.approved ? 'Approved' : 'Declined' + (e.reason ? ': ' + e.reason : ''); }
      if (['tool', 'media', 'confirmation', 'confirmation-resolved'].includes(e.type)) await wait(ms / quiet);
      if (e.type === 'delta') {
        // The words between two tool calls are one bubble, written out over its share of \`words\`.
        let text = ''; const start = i;
        while (events[i]?.type === 'delta') text += events[i++].text;
        if (!text.trim()) { i--; continue; }
        const all = events.filter((x) => x.type === 'delta').map((x) => x.text).join('').length, a = add('a', ''), steps = Math.max(1, Math.min(30, i - start));
        for (let k = 1; k <= steps; k++) { a.innerHTML = md(text.slice(0, Math.ceil(text.length * k / steps))); down(); await wait(words * text.length / all / steps); }
        i--;
      }
    }
    return events.length;
  };
  // A card's Decline asks why: the reason typed into the card, for the server to pass on.
  window.why = async (text, ms) => { const p = [...document.querySelectorAll('.p')].pop(); p.classList.add('done'); const r = p.querySelector('.r'); for (let i = 1; i <= text.length; i++) { r.textContent = 'Why not? ' + text.slice(0, i); await wait(ms / text.length); } await wait(300); };
  window.press = async (which) => { const b = [...document.querySelectorAll('.p button.' + which)].pop(); b.classList.add('down'); await wait(260); b.classList.remove('down'); };
  window.hit = (words) => {
    const walk = document.createTreeWalker([...document.querySelectorAll('.a')].pop(), NodeFilter.SHOW_TEXT), found = [];
    while (walk.nextNode()) for (const w of words) { const k = walk.currentNode.data.indexOf(w); if (k >= 0) { found.push([walk.currentNode, k, w.length]); break; } }
    for (const [n, k, len] of found) { const r = document.createRange(); r.setStart(n, k); r.setEnd(n, k + len); r.surroundContents(document.createElement('mark')); }
    return found.length;
  };
</script></body></html>`;
}
