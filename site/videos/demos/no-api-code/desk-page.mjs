// The returns desk, as one person sees it. Everything it shows and does is a
// GraphQL request to BifrostQL: window.calls holds each one with its answer.
// The buttons are the moves the API lists for this person and this order.
// With proof, one order fills the left half, and the right half shows the last
// request, its answer, and the rows a plain SELECT finds in SQL Server.
export const deskPage = (who, name, role, proof = false) => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Returns desk</title><style>
  *{box-sizing:border-box}body{margin:0;height:100vh;overflow:hidden;background:#eef1f4;color:#17202b;font:22px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;justify-content:space-between;padding:16px 30px;background:#17324d;color:#fff;font-weight:800;font-size:27px}header span{font-size:22px;font-weight:700}
  main{display:grid;grid-template-columns:560px 1fr;gap:26px;padding:22px 30px}h2{margin:0 0 12px;font-size:25px}
  ul{list-style:none;margin:0;padding:0;display:grid;gap:10px}li{display:grid;grid-template-columns:56px 1fr auto;align-items:center;background:#fff;border:3px solid #fff;border-radius:12px;padding:10px 16px}li.on{border-color:#2f6fdd}
  li b{color:#5b6776}li strong{display:block}li small{color:#5b6776;font-size:19px}
  i{font-style:normal;font-weight:700;border-radius:999px;padding:3px 14px;background:#fff0cc;color:#7d5300;font-size:20px}i.shipped{background:#dbe9ff;color:#174ea6}i.cancelled{background:#e4e8ec;color:#4b5563}
  section{background:#fff;border-radius:14px;padding:20px 24px;margin-bottom:18px}
  button{border:0;border-radius:10px;padding:10px 22px;font:inherit;font-weight:700;background:#17324d;color:#fff;margin-right:12px}button.approve{background:#1b7f45}
  label{display:grid;grid-template-columns:110px 1fr;align-items:center;margin-bottom:12px;font-weight:700}input{font:inherit;padding:9px 14px;border:2px solid #b8c2cc;border-radius:10px;min-width:0}
  #say{display:none;font-weight:700;border-radius:12px;padding:14px 20px}#say.bad{display:block;background:#fde7e4;color:#98291a}#say.wait{display:block;background:#fff0cc;color:#7d5300}#say.ok{display:block;background:#dff5e6;color:#12653a}
  p{margin:0 0 12px}
  aside{display:none}.proof main{grid-template-columns:1fr 1fr}.proof #list{display:none}.proof main{font-size:26px}.proof h2{font-size:30px}.proof label{grid-template-columns:130px 1fr}.proof #say{margin-bottom:18px}
  .proof aside{display:grid;gap:18px;align-content:start}aside div{background:#0d1620;color:#dce6ee;border-radius:14px;padding:16px 20px;font:23px/1.45 'JetBrains Mono',Consolas,monospace;min-width:0}
  aside h3{margin:0 0 8px;font:700 22px Inter,'Segoe UI',system-ui,sans-serif;color:#8fb7d6}pre{margin:0;white-space:pre-wrap;overflow-wrap:anywhere;font:inherit}aside pre+h3{margin-top:14px}
  #answer.bad{color:#ffb4a8}.lit{outline:5px solid #e0a100;outline-offset:4px;transition:outline-color .2s}table{border-collapse:collapse;width:100%}td,th{text-align:left;padding:4px 10px 4px 0;font-weight:400}th{color:#8fb7d6}
</style></head><body class="${proof ? 'proof' : ''}"><header>Returns desk<span>${name}, ${role}</span></header><main><div id="list"><h2>Orders</h2><ul id="orders"></ul></div>
<div><section id="order"></section>${role === 'manager' ? '<section><h2>Waiting for approval</h2><div id="pending"></div></section>' : `<section><h2>Refund</h2>
  <label>Amount<input id="amount" inputmode="decimal"></label><label>Reason<input id="reason"></label><button id="send">Ask for refund</button></section>`}<div id="say"></div></div><aside><div><h3>POST /graphql</h3><pre id="request"></pre><h3>Answer</h3><pre id="answer"></pre></div><div><h3>SELECT * FROM refunds</h3><table id="rows"></table></div></aside></main><script>
  const $ = (id) => document.getElementById(id);
  const el = (tag, text, cls) => { const e = document.createElement(tag); if (text !== undefined) e.textContent = text; if (cls) e.className = cls; return e; };
  window.calls = []; window.ready = false;
  // Light one part of the page while the voice names it; no selector puts it out.
  window.light = (sel, text) => { document.querySelectorAll('.lit').forEach((e) => e.classList.remove('lit')); if (sel) [...document.querySelectorAll(sel)].find((e) => !text || e.textContent.includes(text)).classList.add('lit'); }; let selected = 1;
  const ask = async (query) => {
    const r = await fetch('/__stage/graphql-${who}', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query})});
    const a = await r.json(); window.calls.push({query, answer: a}); return a; };
  // The panel on the right: this request and its answer, then the table as SQL Server has it.
  const shown = async (query) => {
    const a = await ask(query), e = a.errors?.[0];
    $('request').textContent = query; $('answer').className = e ? 'bad' : '';
    $('answer').style.fontSize = e && e.message.length > 80 ? '19px' : '';
    $('answer').textContent = e ? e.extensions?.code + '\\n' + e.message : JSON.stringify(a.data);
    const r = await (await fetch('/__stage/sql-rows', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({sql: 'SELECT id, order_id, amount, reason FROM refunds'})})).json();
    const head = el('tr'); head.append(...['id', 'order_id', 'amount', 'reason'].map((c) => el('th', c)));
    window.rows = r.rows; const none = el('td', 'no rows'); none.colSpan = 4;
    $('rows').replaceChildren(head, ...(r.rows.length ? r.rows.map((x) => { const t = el('tr'); t.append(...['id', 'order_id', 'amount', 'reason'].map((c) => el('td', x[c]))); return t; }) : [el('tr')]));
    if (!r.rows.length) $('rows').lastChild.append(none);
    return a; };
  const say = (text, cls) => { $('say').textContent = text; $('say').className = cls; };
  window.load = async (after) => {
    const a = await ask('{ orders(sort: [id_asc]) { data { id status customers { name } order_items { data { quantity products { name } } } } } refunds { data { order_id amount reason } } }');
    if (a.errors) { say(a.errors[0].message, 'bad'); return; }
    const orders = a.data.orders.data, o = orders.find((x) => x.id === selected);
    $('orders').replaceChildren(...orders.map((x) => { const li = el('li', undefined, x.id === selected ? 'on' : ''), d = el('div');
      d.append(el('strong', x.customers.name), el('small', x.order_items.data.map((i) => i.quantity + ' ' + i.products.name).join(', ')));
      li.append(el('b', '#' + x.id), d, el('i', x.status, x.status)); return li; }));
    const steps = '{ orders(filter: {id: {_eq: ' + o.id + '}}) { data { _availableTransitions } } }';
    const moves = (await (after ? ask : shown)(steps)).data.orders.data[0]._availableTransitions.map((to) => { const b = el('button', {shipped: 'Ship', cancelled: 'Cancel order'}[to] || to); b.dataset.to = to;
      b.onclick = async () => { const r = await ask('mutation { orders(update: {id: ' + o.id + ', status: ' + JSON.stringify(to) + '}) }'); if (r.errors) say(r.errors[0].message, 'bad'); await window.load(); }; return b; });
    const paid = a.data.refunds.data.filter((r) => r.order_id === o.id).map((r) => el('p', 'Refunded ' + r.amount + ': ' + r.reason));
    $('order').replaceChildren(el('h2', 'Order ' + o.id + ' · ' + o.customers.name), ...paid, ...(moves.length ? moves : [el('p', 'No step left for you here.')]));
    if ($('pending')) {
      const p = await ask('{ pending_changes(filter: {state: {_eq: "pending"}}) { data { id requester intended_payload } } }');
      $('pending').replaceChildren(...(p.data.pending_changes.data.length ? p.data.pending_changes.data.map((c) => { const d = el('div'), w = JSON.parse(c.intended_payload), b = el('button', 'Approve', 'approve');
        b.onclick = async () => { const r = await shown('mutation { approve(pendingChangeId: ' + c.id + ') }'); say(r.errors ? r.errors[0].message : 'Approved.', r.errors ? 'bad' : 'ok'); await window.load(true); };
        d.append(el('p', 'Order ' + w.order_id + ': ' + w.amount + ', ' + w.reason + ' (asked by ' + c.requester + ')'), b); return d; }) : [el('p', 'Nothing.')]));
    }
    window.ready = true;
  };
  if ($('send')) $('send').onclick = async () => {
    const r = await shown('mutation { refunds(insert: {order_id: ' + selected + ', amount: ' + Number($('amount').value) + ', reason: ' + JSON.stringify($('reason').value) + '}) }');
    if (!r.errors) say('Refunded.', 'ok'); else if (r.errors[0].extensions?.code === 'PENDING_APPROVAL') say('Waiting for a manager to approve it.', 'wait'); else say(r.errors[0].message, 'bad');
  };
  window.load();
</script></body></html>`;
