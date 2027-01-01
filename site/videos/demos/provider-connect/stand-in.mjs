// A local stand-in for a provider such as QuickBooks or Slack: an approval page
// with Approve and Cancel, a code swapped once for tokens, and RFC 7009 revoke.
// It looks like neither brand and says what it is on its page.
//
//   const qb = standIn({name: 'QuickBooks', port, clientId, clientSecret, auth: 'basic', callback, account, token});
//   await qb.start();
//   qb.seen     // [{method, path, status, ...checks}], without codes or tokens
//   qb.issued   // the tokens it gave out, for the stage's own leak check
import crypto from 'node:crypto';
import http from 'node:http';
import {escapeHtml as esc} from '../../stage/html.mjs';

const made = (prefix) => prefix + crypto.randomBytes(24).toString('hex');

export function standIn({name, port, clientId, clientSecret, auth = 'body', callback = {}, account, token = () => ({})}) {
  const seen = [], issued = [], codes = new Map(), refresh = new Set();
  const server = http.createServer(async (req, res) => {
    let body = '';
    for await (const c of req) body += c;
    const u = new URL(req.url, `http://127.0.0.1:${port}`);
    const form = Object.fromEntries(new URLSearchParams(body));
    const q = Object.fromEntries(u.searchParams);
    const answer = (status, headers, text, checks = {}) => {
      seen.push({method: req.method, path: u.pathname, status, ...checks});
      res.writeHead(status, {'Cache-Control': 'no-store', ...headers});
      res.end(text);
    };
    const json = (status, o, checks) => answer(status, {'Content-Type': 'application/json'}, JSON.stringify(o), checks);

    if (req.method === 'GET' && u.pathname === '/authorize' && q.client_id === clientId) {
      return answer(200, {'Content-Type': 'text/html; charset=utf-8'}, approvalPage({name, account, q, action: `/approve${u.search}`}));
    }
    if (req.method === 'POST' && u.pathname === '/approve') {
      const back = new URL(q.redirect_uri);
      back.searchParams.set('state', q.state);
      if (form.answer === 'approve') {
        const code = made('');
        codes.set(code, q.redirect_uri);
        back.searchParams.set('code', code);
        for (const [k, v] of Object.entries(callback)) back.searchParams.set(k, v);
      } else back.searchParams.set('error', 'access_denied');
      return answer(302, {Location: back.toString()});
    }

    const basic = `Basic ${Buffer.from(`${clientId}:${clientSecret}`).toString('base64')}`;
    const clientOk = auth === 'basic' ? req.headers.authorization === basic : form.client_id === clientId && form.client_secret === clientSecret;
    if (req.method === 'POST' && u.pathname === '/token') {
      const codeOk = codes.has(form.code) && codes.get(form.code) === form.redirect_uri;
      codes.delete(form.code);
      if (!clientOk || !codeOk) return json(400, {error: 'invalid_grant'}, {clientOk, codeOk});
      const tokens = {access_token: made('at-'), token_type: 'bearer', ...token(made)};
      if (tokens.refresh_token) refresh.add(tokens.refresh_token);
      issued.push(...[tokens.access_token, tokens.refresh_token].filter(Boolean));
      return json(200, tokens, {clientOk, codeOk});
    }
    if (req.method === 'POST' && u.pathname === '/revoke') {
      return answer(clientOk ? 200 : 401, {}, '', {clientOk, hint: form.token_type_hint, isRefreshToken: refresh.delete(form.token)});
    }
    return answer(404, {}, '');
  });
  return {seen, issued, start: () => new Promise((ok, fail) => server.once('error', fail).listen(port, '127.0.0.1', ok))};
}

const approvalPage = ({name, account, q, action}) => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(name)} stand-in</title><style>
  *{box-sizing:border-box}
  html,body{margin:0;height:100%;background:#e9eaee;color:#23262d;overflow:hidden;font:24px/1.4 'DejaVu Sans','Segoe UI',system-ui,sans-serif}
  .label{height:72px;display:flex;align-items:center;justify-content:center;background:#e3b341;color:#1c1400;font-weight:800;font-size:28px}
  main{width:min(660px,calc(100% - 40px));margin:34px auto 0;background:#fff;border:2px solid #b9bdc7;border-radius:6px;padding:26px 32px}
  h1{margin:0 0 16px;font-size:30px;line-height:1.25}
  p{margin:0 0 8px;display:flex;align-items:baseline;gap:14px}p b{min-width:126px;color:#5d626e;font-weight:600}
  code{font:600 22px 'DejaVu Sans Mono',monospace}
  form{display:flex;gap:18px;margin-top:24px}
  button{flex:1;font:700 27px 'DejaVu Sans','Segoe UI',system-ui,sans-serif;padding:14px;border-radius:6px;border:2px solid #444a57;background:#fff;color:#23262d;cursor:pointer}
  button[value=approve]{background:#444a57;color:#fff}
  small{display:block;margin-top:22px;text-align:center;font-size:22px;color:#4a4f5a}
</style></head><body><div class="label">local stand-in for ${esc(name)}</div>
<main><h1>Trail Shop asks for access</h1>
<p><b>App</b><code>${esc(q.client_id)}</code></p><p><b>Access</b><code>${esc(q.scope)}</code></p><p><b>${esc(account[0])}</b>${esc(account[1])}</p>
<form method="post" action="${esc(action)}"><button name="answer" value="approve">Approve</button><button name="answer" value="cancel">Cancel</button></form></main>
<small>A real approval page needs a developer account.</small></body></html>`;
