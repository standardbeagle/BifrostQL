// The shop's order list. window.load(way, {items}) asks the stage for the rows
// one way or the other and draws what came back; window.draw(orders, items)
// draws rows that are already here; window.loaded counts the loads
// and window.rows is the last answer.
export const ordersPage = () => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Orders</title><style>
  *{box-sizing:border-box}body{margin:0;height:100vh;display:flex;flex-direction:column;overflow:hidden;background:#eef1f4;color:#17202b;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{flex:none;display:flex;justify-content:space-between;align-items:center;padding:14px 28px;background:#17324d;color:#fff;font-weight:800;font-size:25px}
  header span{font-size:21px;font-weight:700}main{flex:1;overflow:hidden;padding:0 28px}
  table{width:100%;border-collapse:collapse;background:#fff}th{position:sticky;top:0;background:#fff;color:#5b6776;font-size:19px}
  td,th{text-align:left;padding:12px 20px;border-bottom:1px solid #e4e8ec}td:first-child{font-weight:700}
  td i{font-style:normal;border-radius:999px;padding:3px 14px;background:#dbe9ff;color:#174ea6;font-weight:700}#same{display:none;flex:none;padding:14px 28px;background:#12653a;color:#fff;font-weight:800;font-size:28px}#same.on{display:block}td i.open{background:#fff0cc;color:#8a5a00}
</style></head><body><header>Shop · Orders<span id="count"></span></header><main><table><thead></thead><tbody></tbody></table></main><div id="same"></div>
<script>
  window.loaded = 0;
  window.load = async (way, {items = false} = {}) => {
    const r = await fetch('/__stage/orders', {method: 'POST', body: JSON.stringify({way})});
    const {orders, error} = await r.json();
    if (error) throw new Error(error);
    window.draw(orders, items);
  };
  window.draw = (orders, items) => {
    window.rows = orders;
    const cell = (row, tag, text, cls) => { const c = document.createElement(tag); if (cls !== undefined) { const i = document.createElement('i'); i.className = cls; i.textContent = text; c.append(i); } else c.textContent = text; row.append(c); };
    const head = document.createElement('tr'); for (const h of ['Order', 'Customer', 'Status', ...(items ? ['Items'] : [])]) cell(head, 'th', h);
    document.querySelector('thead').replaceChildren(head);
    document.querySelector('tbody').replaceChildren(...orders.map((o) => { const row = document.createElement('tr');
      cell(row, 'td', o.id); cell(row, 'td', o.customer); cell(row, 'td', o.status, o.status); if (items) cell(row, 'td', o.items.join(', ')); return row; }));
    document.getElementById('count').textContent = orders.length + ' orders'; document.getElementById('same').className = '';
    window.loaded += 1;
  };
  // Compares the rows on screen with another answer, row by row, and says how many are the same.
  window.compareRows = (others, text) => { const n = window.rows.filter((r, i) => JSON.stringify(r) === JSON.stringify(others[i])).length;
    const s = document.getElementById('same'); s.textContent = n + ' of ' + window.rows.length + ' ' + text; s.className = n === window.rows.length ? 'on' : ''; return n; };
  window.scrollList = (ms) => { const m = document.querySelector('main'), end = m.scrollHeight - m.clientHeight, t0 = performance.now();
    const step = (t) => { const p = Math.min(1, (t - t0) / ms); m.scrollTop = end * p; if (p < 1) requestAnimationFrame(step); }; requestAnimationFrame(step); };
</script></body></html>`;
