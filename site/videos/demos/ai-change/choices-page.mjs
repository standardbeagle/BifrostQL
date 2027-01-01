// The two usual answers to "may the AI change things?", as a drawing of common practice:
//   window.way(0)  reading only: a person types the change in elsewhere
//   window.way(1)  a login that can write: nobody looks before it happens
export function choicesPage() {
  const row = (a, b, c, cls) => `<section><div class="box ai"><b>Claude</b><span>${a}</span></div><div class="line"></div><div class="box mid ${cls}"><b>${b}</b><span>${c}</span></div><div class="line"></div><div class="box db"><b>SQL Server</b><span>the orders table</span></div></section>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:23px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  h1{position:fixed;left:40px;top:18px;margin:0;font-size:22px;color:#9aa4b0}main{display:grid;grid-template-rows:1fr 1fr;gap:26px;height:100%;padding:64px 40px 30px;box-sizing:border-box}
  section{display:grid;grid-template-columns:270px 1fr 430px 1fr 260px;align-items:center;opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}section.on{opacity:1;transform:none}
  .box{border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:22px 24px}b{display:block;font-size:28px;font-weight:800}span{color:#9aa4b0;font-weight:600}
  .ai{border-color:#d2a8ff}.db{border-color:#58a6ff}.mid{border:3px dashed #d29922}.mid.none{border-color:#ff7b72}.none b{color:#ff7b72}.line{border-top:3px dashed #d29922}
</style></head><body><h1>Without BifrostQL</h1><main>${row('may only read', 'Wes, in another screen', 'types the change in by hand', '')}${row('may write', 'Nobody looks first', 'the row changes when Claude decides', 'none')}</main>
<script>window.way = (i) => document.querySelectorAll('section')[i].classList.add('on');</script></body></html>`;
}
