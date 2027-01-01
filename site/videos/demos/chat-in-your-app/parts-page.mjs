// What a chat in an app needs behind it, as a drawing of common practice:
//   window.part(i)   shows the i-th thing that has to be built
//   window.ours()    turns them green: BifrostQL does them
import {escapeHtml} from '../../stage/html.mjs';

const PARTS = [
  ['A place for conversations', 'what was asked, what came back'],
  ['Access to the data', 'one lookup tool per allowed table'],
  ['The back and forth', 'the model asks, the server looks up, the answer streams'],
  ['Who may see what', 'lookups run as the signed-in person'],
];
export function partsPage() {
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Shop</title><style>
  html,body{margin:0;height:100%;background:#010409;color:#e6edf3;overflow:hidden;font:23px/1.35 Inter,'Segoe UI',system-ui,sans-serif}
  main{display:grid;grid-template-columns:330px 90px 1fr;align-items:center;height:100%;padding:0 44px;box-sizing:border-box}
  b{display:block;font-size:29px;font-weight:800}span{color:#9aa4b0;font-weight:600}
  .box{border:2px solid #2f3947;border-radius:14px;background:#0d1117;padding:16px 26px}.app{border-color:#58a6ff}
  .line{border-top:4px solid #2f3947}.parts{display:grid;gap:14px}
  .parts .box{border:3px dashed #d29922;opacity:0;transform:translateX(16px);transition:opacity .4s,transform .4s,border-color .4s}.parts .on{opacity:1;transform:none}
  h2{margin:0;font-size:26px;color:#3fb950;opacity:0;transition:opacity .4s}.ours h2{opacity:1}.ours .box{border:3px solid #3fb950}
</style></head><body><main><div class="box app"><b>The shop's app</b><span>with a chat panel</span></div><div class="line"></div>
<div class="parts"><h2>BifrostQL</h2>${PARTS.map(([t, s]) => `<div class="box"><b>${escapeHtml(t)}</b><span>${escapeHtml(s)}</span></div>`).join('')}</div></main>
<script>window.part = (i) => document.querySelectorAll('.parts .box')[i].classList.add('on');
window.ours = () => document.querySelector('.parts').classList.add('ours');</script></body></html>`;
}
