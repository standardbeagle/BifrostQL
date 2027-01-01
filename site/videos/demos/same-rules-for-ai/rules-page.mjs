// The host's settings file with its two rules and, under it, what the rules
// work with: the region in each person's access token (decoded from the token
// the assistant really sends) and the tables no row rule covers. The take
// reveals the lower half as the voice gets there:
//   window.tokens()   the two tokens
//   window.open_()    the tables without a row rule
import {settingsPage} from '../../stage/console-page.mjs';
import {escapeHtml} from '../../stage/html.mjs';

export function rulesPage(json, {mark, tokens, claim, open}) {
  const style = `<style>
  .low{position:fixed;left:26px;right:26px;bottom:20px;display:grid;gap:14px;font:600 21px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  .two{display:grid;grid-template-columns:1fr 1fr;gap:16px}
  .card{border:2px solid var(--c,#484f58);border-radius:12px;padding:12px 18px;color:#c9d1d9}.card b{display:block;font:800 20px Inter,'Segoe UI',system-ui,sans-serif;color:var(--c,#e6edf3);margin-bottom:4px}
  .card em{font-style:normal;color:var(--c)}
  .hide{opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}.show{opacity:1;transform:none}</style>`;
  const card = (t) => `<div class="card" style="--c:${t.color}"><b>${escapeHtml(t.name)}'s access token</b>"${escapeHtml(claim)}": <em>"${escapeHtml(t.claims[claim])}"</em></div>`;
  const low = `<div class="low"><div class="two hide" data-on="tokens">${tokens.map(card).join('')}</div>
  <div class="card hide" data-on="open"><b>No row rule yet: open to everyone with a token</b>${open.map(escapeHtml).join(' · ')}</div></div>
  <script>for (const k of ['tokens', 'open']) window[k === 'open' ? 'open_' : k] = () => document.querySelector('[data-on="' + k + '"]').classList.add('show');</script>`;
  return settingsPage('appsettings.json', 'the BifrostQL host', json, {size: 20, mark}).replace('</head>', style + '</head>').replace('</body>', low + '</body>');
}
