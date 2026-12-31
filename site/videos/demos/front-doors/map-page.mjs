// The shop's integrations as a map: the database on the left, the tools on the
// right, and between them the piece of glue each tool usually gets. A drawing
// of common practice, not a measurement; the product's own part of the film is
// the real thing. The take reveals it word by word:
//   window.tool(i)   a tool appears
//   window.glue(i)   its glue appears, with the lines on both sides
//   window.rules()   every piece of glue has its own login and region rule
//   window.ship()    order 1 ships in the database; the copies still say open
//   window.bifrost() one service takes the place of the glue
const ROWS = [
  {tool: 'Web app', wants: 'GraphQL', glue: 'API code', how: 'written by hand'},
  {tool: 'Analyst', wants: 'psql', glue: 'Postgres copy', how: 'every night', copy: true},
  {tool: 'Old service', wants: 'Redis', glue: 'Redis cache', how: 'and its sync job', copy: true},
  {tool: 'Bookkeeper', wants: 'OData feed', glue: 'Export', how: 'every week', copy: true},
];

export function mapPage() {
  const row = (r, i) => `
    <div class="line l1" data-glue="${i}" style="grid-row:${i + 1}"></div>
    <div class="glue" data-glue="${i}" style="grid-row:${i + 1}"><div><b>${r.glue}</b><span>${r.how}</span></div>
      <p><em class="rule">own login</em><em class="rule">own region rule</em>${r.copy ? '<em class="stale">order 1: open</em>' : ''}</p></div>
    <div class="line l2" data-glue="${i}" style="grid-row:${i + 1}"></div>
    <div class="tool" data-tool="${i}" style="grid-row:${i + 1}"><b>${r.tool}</b><span>${r.wants}</span></div>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:20px/1.3 Inter,'Segoe UI',system-ui,sans-serif}
  main{position:relative;display:grid;grid-template:repeat(4,1fr)/270px 70px 1fr 70px 270px;gap:18px 0;height:100%;padding:26px 34px;box-sizing:border-box}
  b{display:block;font-size:27px;font-weight:800}span{color:#9aa4b0;font-weight:600}
  .db,.tool,.glue,.bifrost{box-sizing:border-box;border:2px solid #2f3947;border-radius:12px;background:#0d1117;display:flex;flex-direction:column;justify-content:center;padding:0 22px}
  .db{grid-area:1/1/5/2;border-color:#58a6ff}.db code{margin-top:26px;font:600 21px 'JetBrains Mono','DejaVu Sans Mono',monospace;color:#c9d1d9}
  .db code i{font-style:normal;border-radius:5px;padding:1px 6px;margin-left:-6px;transition:background .3s,color .3s}
  .tool{grid-column:5}.tool span{color:#79c0ff;font-family:'JetBrains Mono','DejaVu Sans Mono',monospace}
  .glue{grid-column:3;border-style:dashed;border-color:#d29922}.glue div{display:flex;align-items:baseline;gap:12px}
  .glue p{display:flex;gap:9px;margin:9px 0 0;height:31px}
  em{font-style:normal;font-weight:700;font-size:17px;line-height:27px;border:2px solid;border-radius:7px;padding:0 9px;white-space:nowrap}
  .rule{color:#e3b341;border-color:#7a5c14}.stale{color:#ff7b72;border-color:#f85149;background:rgba(248,81,73,.16)}
  .line{align-self:center;height:0;border-top:3px dashed #d29922}.l1{grid-column:2}.l2{grid-column:4}
  .bifrost{position:absolute;left:374px;right:374px;top:26px;bottom:26px;border-color:#3fb950;background:#0d1a12;align-items:center;text-align:center}
  .bifrost b{font-size:46px}.bifrost strong{margin-top:22px;font-size:29px;color:#7ee787}.bifrost u{text-decoration:none;font-size:25px;color:#c9d1d9;margin-top:4px}
  [data-tool],[data-glue],.rule,.stale,.bifrost{opacity:0;transition:opacity .4s,transform .4s;transform:translateY(8px)}
  .on{opacity:1!important;transform:none!important}
  body.shipped .db code i{background:rgba(63,185,80,.25);color:#7ee787}
  body.one .glue{opacity:0!important;transform:scale(.9)!important}body.one .l2{border-top:4px solid #3fb950}body.one .l1{opacity:0!important}
  .only{position:absolute;left:304px;width:70px;top:50%;border-top:6px solid #3fb950;opacity:0;transition:opacity .4s .3s}body.one .only{opacity:1}
  body.one .bifrost{opacity:1;transform:none;transition-delay:.3s}body.one .tool{border-color:#3fb950}
</style></head><body><main>
  <div class="db"><b>SQL Server</b><span>the shop's database</span><code>orders</code><code style="margin-top:4px"><i id="one">order 1: open</i></code></div>
  ${ROWS.map(row).join('')}
  <div class="only"></div>
  <div class="bifrost"><b>BifrostQL</b><strong>one config</strong><u>many ways in</u></div>
</main><script>
  const on = (sel) => document.querySelectorAll(sel).forEach((e) => e.classList.add('on'));
  window.tool = (i) => on('[data-tool="' + i + '"]');
  window.glue = (i) => on('[data-glue="' + i + '"]');
  window.rules = () => on('.rule');
  window.ship = () => { document.getElementById('one').textContent = 'order 1: shipped'; document.body.classList.add('shipped'); setTimeout(() => on('.stale'), 900); };
  window.bifrost = () => { document.getElementById('one').textContent = 'order 1: open'; document.body.classList.remove('shipped'); document.body.classList.add('one'); };
</script></body></html>`;
}
