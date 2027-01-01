// The two usual ways to let an assistant at a database, as a drawing of common
// practice, and BifrostQL's. The take reveals each as the voice gets there:
//   window.way(0)  export the tables; window.stale() an order ships, the copy still says open
//   window.way(1)  hand over the login; window.all() what that login can do
//   window.way(2)  BifrostQL in between
export function waysPage() {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  main{display:grid;grid-template-rows:1fr 1fr 1fr;gap:18px;height:100%;padding:24px 34px;box-sizing:border-box}
  section{display:grid;grid-template-columns:300px 1fr 330px 1fr 270px;align-items:center}
  .box{border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:16px 22px}
  b{display:block;font-size:28px;font-weight:800}span{color:#9aa4b0;font-weight:600}
  code{display:inline-block;margin-top:8px;white-space:nowrap;font:600 21px 'JetBrains Mono','DejaVu Sans Mono',monospace;border-radius:6px;padding:2px 9px;transition:background .3s,color .3s}
  .db{border-color:#58a6ff}.glue{border-style:dashed;border-color:#d29922}.line{border-top:3px dashed #d29922}
  .ours .glue{border:3px solid #3fb950}.ours .line{border-top:4px solid #3fb950}.ours code{margin-top:8px}
  .bad{color:#ff7b72;background:rgba(248,81,73,.16)}.good{color:#7ee787;background:rgba(63,185,80,.25)}
  section>*,.late{opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}.on>*,.late.on{opacity:1;transform:none}
</style></head><body><main>
  <section><div class="box db"><b>SQL Server</b><span>the shop's database</span><br><code id="live">order 2: open</code></div><div class="line"></div>
    <div class="box glue"><b>Exported tables</b><span>pasted into the chat</span><br><code id="copy">order 2: open</code></div><div class="line"></div><div class="box"><b>AI assistant</b><span>reads the copy</span></div></section>
  <section><div class="box db"><b>SQL Server</b><span>the shop's database</span></div><div class="line"></div>
    <div class="box glue"><b>Database login</b><span>handed to the assistant</span><br><code class="bad late" id="all">read, change, delete</code></div><div class="line"></div><div class="box"><b>AI assistant</b><span>writes its own SQL</span></div></section>
  <section class="ours"><div class="box db"><b>SQL Server</b><span>the live tables</span></div><div class="line"></div>
    <div class="box glue"><b>BifrostQL</b><span>in front of the database</span><br><code class="good">tools for reading</code></div><div class="line"></div><div class="box"><b>AI assistant</b><span>calls the tools</span></div></section>
</main><script>
  const $ = (id) => document.getElementById(id);
  window.way = (i) => document.querySelectorAll('section')[i].classList.add('on');
  window.stale = () => { $('live').textContent = 'order 2: shipped'; $('live').className = 'good'; $('copy').className = 'bad'; };
  window.all = () => $('all').classList.add('on');
</script></body></html>`;
}
