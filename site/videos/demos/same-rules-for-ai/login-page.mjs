// How an assistant usually gets at a database: one login for everyone. A
// drawing of common practice, over the shop's real five orders. The take
// reveals it as the voice gets there:
//   window.login()    the one login, and every row it reads
//   window.prompt_()  the region asked for in the prompt
import {escapeHtml} from '../../stage/html.mjs';

export function loginPage(people, orders) {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  main{display:grid;grid-template:1fr/230px 60px 330px 90px 1fr;align-items:center;height:100%;padding:0 34px;box-sizing:border-box}
  b{display:block;font-size:28px;font-weight:800}span{color:#9aa4b0;font-weight:600}
  .box{border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:20px 22px}
  .who{display:grid;gap:26px}.who .box{border-color:var(--c)}.who b{color:var(--c)}
  .line{border-top:4px solid #2f3947}
  .key{border-color:#d29922;margin-top:22px}.key b{color:#e3b341;font-size:25px}
  .ask{border-style:dashed;margin-top:22px;font-style:italic}
  table{border-collapse:collapse;width:100%;font:600 22px 'JetBrains Mono','DejaVu Sans Mono',monospace}
  td,th{text-align:left;padding:9px 14px;border-bottom:1px solid #2a313c}th{color:#9aa4b0}
  i{font-style:normal;border:2px solid var(--c);color:var(--c);border-radius:999px;padding:1px 12px}
  .hide{opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}.on{opacity:1;transform:none}
</style></head><body><main>
  <div class="who">${people.map((p) => `<div class="box" style="--c:${p.color}"><b>${escapeHtml(p.name)}</b><span>${escapeHtml(p.region)}</span></div>`).join('')}</div>
  <div class="line"></div>
  <div><div class="box"><b>AI assistant</b><span>the same for everyone</span></div>
    <div class="box key hide" data-on="login"><b>one database login</b><span>reads every order</span></div>
    <div class="box ask hide" data-on="prompt">“Only talk about west’s orders, please.”</div></div>
  <div class="line hide" data-on="login"></div>
  <div class="box hide" data-on="login"><b>orders</b><table><tr><th>id</th><th>region</th><th>status</th></tr>
    ${orders.map((o) => `<tr><td>${escapeHtml(o.id)}</td><td><i style="--c:${people.find((p) => p.region === o.region).color}">${escapeHtml(o.region)}</i></td><td>${escapeHtml(o.status)}</td></tr>`).join('')}</table></div>
</main><script>
  const on = (k) => document.querySelectorAll('[data-on="' + k + '"]').forEach((e) => e.classList.add('on'));
  window.login = () => on('login');
  window.prompt_ = () => on('prompt');
</script></body></html>`;
}
