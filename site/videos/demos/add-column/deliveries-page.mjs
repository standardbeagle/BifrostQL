// The driver's list of open orders. window.load(phone) asks the API for it, with
// or without the customer's phone, and draws what came back; an answer with an
// error draws nothing and is returned to the take in window.last.
export const QUERY = (phone) => `{ orders(filter: {status: {_eq: "open"}}, sort: [id_asc]) { data { id region customers { name ${phone ? 'phone ' : ''}} order_items { data { quantity products { name } } } } } }`;
export const deliveriesPage = () => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Deliveries</title><style>
  *{box-sizing:border-box}body{margin:0;height:100vh;overflow:hidden;background:#eef1f4;color:#17202b;font:25px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{display:flex;justify-content:space-between;padding:18px 32px;background:#17324d;color:#fff;font-weight:800;font-size:28px}header span{font-weight:600;font-size:23px}
  ul{list-style:none;margin:0;padding:22px 32px;display:flex;flex-direction:column;gap:16px}
  li{display:grid;grid-template-columns:110px 1fr 320px;align-items:center;background:#fff;border-radius:14px;padding:20px 26px;box-shadow:0 1px 4px #0002}
  li>b{font-size:25px;color:#5b6776}strong{display:block;font-size:30px}small{font-size:22px;color:#5b6776}
  em{justify-self:end;font-style:normal;font-weight:800;font-size:30px;border-radius:999px;padding:8px 24px;background:#dff5e6;color:#12653a}em.none{background:#fde7e4;color:#a32b1b;font-size:23px}
</style></head><body><header>Today's deliveries<span>Driver: Devon</span></header><ul></ul><script>
  window.load = async (phone) => {
    const q = phone ? ${JSON.stringify(QUERY(true))} : ${JSON.stringify(QUERY(false))};
    const r = await fetch('/__stage/graphql-admin', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query: q})});
    window.last = await r.json();
    if (window.last.errors) return;
    const el = (tag, text, cls) => { const e = document.createElement(tag); e.textContent = text; if (cls) e.className = cls; return e; };
    document.querySelector('ul').replaceChildren(...window.last.data.orders.data.map((o) => { const li = document.createElement('li'), who = document.createElement('div');
      who.append(el('strong', o.customers.name), el('small', o.order_items.data.map((i) => i.quantity + ' ' + i.products.name).join(', ')));
      li.append(el('b', '#' + o.id), who, o.customers.phone ? el('em', o.customers.phone) : el('em', 'no phone number', 'none')); return li; }));
  };
</script></body></html>`;
