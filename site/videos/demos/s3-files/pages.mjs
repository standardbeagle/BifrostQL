// The film's own pages. The tables hold rows read from SQL Server, and the
// file list what is on disk, when the page loads.
import {escapeHtml as esc} from '../../stage/html.mjs';

const MONO = `'JetBrains Mono','DejaVu Sans Mono',monospace`;
const CSS = `
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:22px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  header{padding:14px 30px;background:#161b22;border-bottom:1px solid #2a313c;color:#8b949e;font-weight:600;font-size:18px}
  header b{color:#e6edf3;font-size:22px;margin-right:12px}
  main{padding:20px 34px}h2{margin:0 0 10px;font-size:24px}h2 span{color:#8b949e;font-weight:600;font-size:20px;margin-left:12px}
  table{border-collapse:collapse;width:100%;font:22px/1 ${MONO}}
  th{text-align:left;color:#8b949e;font-weight:600;font-size:20px;padding:0 11px 10px;border-bottom:2px solid #2f3947}
  td{padding:11px 11px;border-bottom:1px solid #1c2330;white-space:nowrap;transition:color .4s}
  tr{transition:background .4s}tr.on{background:rgba(88,166,255,.18)}tr.on .file{color:#a5d6ff}tr.new{background:rgba(63,185,80,.22)}tr.new .file{color:#7ee787}
  .null{color:#6e7681}tr.none{background:rgba(240,136,62,.2)}tr.none .file{color:#f0a35e}`;
const page = (title, sub, css, body, script = '') => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${CSS}${css}</style></head>
<body><header><b>${esc(title)}</b>${esc(sub)}</header>${body}<script>${script}</script></body></html>`;

// A stage page (terminal, settings) at the film's type size, plus
// window.hit(...texts): marks each text wherever the page prints it.
export const large = (html, size, {pad = 30, line = 1.55} = {}) => html.replace('</head>', `<style>main{font-size:${size}px;line-height:${line};padding:${pad}px 40px}.out{color:#c9d1d9}
  ::highlight(hit){background:#1a7f37;color:#fff}</style></head>`).replace('</body>', `<script>
  window.hit = (...texts) => {
    const found = [];
    const walk = document.createTreeWalker(document.querySelector('main'), NodeFilter.SHOW_TEXT);
    while (walk.nextNode()) for (const t of texts) {
      const at = walk.currentNode.data.indexOf(t);
      if (at >= 0) { const r = new Range(); r.setStart(walk.currentNode, at); r.setEnd(walk.currentNode, at + t.length); found.push([t, r]); }
    }
    CSS.highlights.set('hit', new Highlight(...found.map(([, r]) => r)));
    return texts.filter((t) => !found.some(([f]) => f === t)); // what the page doesn't print
  };</script></body>`);

// dbo.orders, where the invoice column shows the file its pointer names, over
// the files on disk. window.lit(ids, 'table'|'disk', tone) lights rows.
export function ordersPage({orders, folder, files}) {
  const cell = (v, cls = '') => `<td class="${cls}${v === 'NULL' ? ' null' : ''}">${esc(v)}</td>`;
  return page('Shop', 'SQL Server', 'h2.second{margin-top:26px}', `<main>
    <h2>dbo.orders</h2><table><tr><th>id</th><th>customer</th><th>region</th><th>status</th><th>invoice</th></tr>
      ${orders.map(([id, customer, region, status, file]) => `<tr data-in="table" data-id="${esc(id)}">${cell(id)}${cell(customer)}${cell(region)}${cell(status)}${cell(file, 'file')}</tr>`).join('')}</table>
    <h2 class="second">On disk<span>${esc(folder)}</span></h2><table>
      ${files.map(({name, size}) => `<tr data-in="disk" data-id="${esc(name.match(/(\d+)_/)?.[1] ?? '')}">${cell(name, 'file')}${cell(`${size} bytes`)}</tr>`).join('')}</table></main>`,
  `window.lit = (ids, where, tone = 'on') => document.querySelectorAll('tr[data-id]').forEach((tr) => { tr.className = ids.includes(Number(tr.dataset.id)) && (!where || tr.dataset.in === where) ? tone : ''; });`);
}

// Priya wants west's invoices as files; an export job carries them out of SQL
// Server. window.step(n) reveals 1 the folder, 2 the export job, 3 where the
// invoices come from, 4 BifrostQL in the job's place.
export function exportPage() {
  return page("Priya, west's books", 'the shop', `
    main{display:grid;grid-template-columns:1fr 400px 1fr;gap:0 24px;padding:110px 44px;align-items:center}
    section{border:3px solid #2f3947;border-radius:14px;background:#0d1117;padding:26px 28px;height:330px;box-sizing:border-box}
    section b{font-size:29px}section p{margin:6px 0 22px;color:#9aa4b0;font-size:23px}
    .row{font:25px/1 ${MONO};padding:15px 14px;border-radius:7px;margin:8px 0;background:#161b22}
    .mid{position:relative;height:330px;text-align:center}.mid>div{position:absolute;inset:0;display:flex;flex-direction:column;justify-content:center}
    .mid b{display:block;border:3px dashed #f0883e;border-radius:12px;padding:24px 10px;font-size:29px;color:#f0a35e}.mid i{font-style:normal;font-size:60px;color:#8b949e}
    .mid .bifrost b{border:3px solid #3fb950;color:#7ee787;background:#0d1117}.mid .bifrost span{font-size:25px;color:#c9d1d9;margin-top:16px}
    [data-s]{opacity:0;transform:translateY(8px);transition:opacity .4s,transform .4s}[data-s].on{opacity:1;transform:none}`,
  `<main><section data-s="1"><b>SQL Server</b><p>which order has which PDF</p><div class="row">order 1 → a PDF</div><div class="row">order 3 → a PDF</div></section>
    <div class="mid"><div data-s="2" data-until="3"><b>an export job</b><i>→</i></div><div class="bifrost" data-s="4"><b>BifrostQL</b><span>an ordinary S3 tool</span><i>→</i></div></div>
    <section data-s="1"><b>Priya's folder</b><p>invoices, as files</p><div class="row">invoice 1</div><div class="row">invoice 3</div></section></main>`,
  `window.step = (n) => document.querySelectorAll('[data-s]').forEach((e) => e.classList.toggle('on', Number(e.dataset.s) <= n && n <= Number(e.dataset.until || 9)));`);
}

// The downloaded PDF's page, as drawn from the file.
export const pdfPage = (name, sub, png) => page(name, sub, 'main{display:flex;justify-content:center;padding:22px}img{height:550px;background:#fff;border-radius:4px;box-shadow:0 10px 50px #000}',
  `<main><img id="pdf" alt="" src="data:image/png;base64,${png.toString('base64')}"></main>`);
