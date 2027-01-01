// s3-files: one continuous take on the stage's frame page.
//
//   1. Priya wants west's invoices as files, and the export job between.
//   2. SQL Server's orders table: the PDFs its invoice column points to, and order 4 with none.
//   3. BifrostQL's settings: file columns, the S3 endpoint, a key per region.
//   4. The real AWS command line: tables as buckets, west's files, east's file.
//   5. Invoice 1 downloaded, opened, and compared with the file on disk.
//   6. An upload for order 4, and SQL Server's row after it.
//   7. The real rclone, with Priya's config: three files, the new one too.
//   8. What the endpoint refuses.
//
// Both clients, every answer and every row are live; the take stops when an
// answer is not the one the narration claims.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  trouble: [[4000, 3], [6900, 4]], column: 1700, disk: 4100, none: 5500,
  config: [[1800, 'dbo.orders.invoice'], [4300, 'S3', 'Enabled']], keys: [[400, 'tenant-filter: region'], [3500, 'AccessKeys', 'west'], [5100, 'AccessKeys', 'west', 'east']],
  point: 300, ls: 1500, buckets: [[3000, ' orders']],
  west: 400, invoices: 2600, east: 200, invoice2: 2900, rule: 6100,
  download: 300, open: 2000, sum: 3400, match: 5800, writes: 1700, upload: 3200, stored: 5300,
  conf: [[1300, 'endpoint'], [2100, 'endpoint', 'access_key_id', 'secret_access_key']], copy: 3000, folder: 4700,
  row: 1300, multipart: 5000,
};

export default async function run(d) {
  const stage = stageClient(d);
  const {endpoint, folder} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (url, ready) => showMain(d, url, ready, {cover: false});
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const hit = async (...texts) => {
    const missing = await cf().evaluate((ts) => window.hit(...ts), texts);
    must(!missing.length, `the page prints ${missing}`);
  };
  const lit = (...a) => cf().evaluate((x) => window.lit(...x), a);
  const term = (...lines) => cf().evaluate((ls) => window.termSet(ls), lines);
  const cmd = (s) => ({t: 'cmd', s});
  const ran = (r) => [cmd(r.cmd), {t: 'out', s: r.out}];
  const on = (page) => (...lines) => async () => { await show(at(page), () => typeof window.termSet === 'function'); await term(...lines); };
  const terminal = on('/terminal'), small = on('/terminal-small');
  const orders = () => show(at('/orders'), () => typeof window.lit === 'function');
  const config = () => show(at('/config'), () => typeof window.hit === 'function');
  const aws = (args, o = {}) => stage.act('aws', {args, ...o});
  const keysIn = (r) => r.out.match(/invoice\/\d+/g) || [];

  // --- 1. The export job ------------------------------------------------------------------------------------
  await cf().waitForFunction(() => typeof window.step === 'function', null, {timeout: 20000});
  await cf().evaluate(() => window.step(1)); // Priya's folder is there from the first picture on
  await d.sleep(450);
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: cf().locator('section').last(), ms: 3800, scale: 1}); // open on motion, out to the whole page
  d.mark('open');
  const n1 = beat('n1');
  for (const [ms, n] of CUES.trouble) { await n1.at(ms); await cf().evaluate((s) => window.step(s), n); }
  await d.sleep(450);
  d.mark('see-export');
  await n1.said;

  // --- 2. The table, and the files ----------------------------------------------------------------------------
  must((await stage.act('stored', {id: 4})).file === 'NULL', 'order 4 has no invoice yet');
  await cut(orders);
  const n2 = beat('n2');
  await n2.at(CUES.column);
  await lit([1, 2, 3], 'table');
  await n2.at(CUES.disk);
  await lit([1, 2, 3], null);
  await d.sleep(450);
  d.mark('see-orders');
  await n2.at(CUES.none);
  await lit([4], 'table', 'none');
  await d.sleep(450);
  d.mark('see-order4-none');
  await n2.said;

  // --- 3. The settings ----------------------------------------------------------------------------------------
  await cut(config);
  const n3 = beat('n3');
  for (const [ms, ...texts] of CUES.config) { await n3.at(ms); await hit(...texts); d.mark(`see-config-${ms}`); await d.sleep(200); }
  await n3.said;
  // The command line takes its time to start, so the three listings run while the settings are still on screen.
  const listings = Promise.all([aws('s3 ls --profile west'), aws('s3 ls s3://orders/ --recursive --profile west'), aws('s3 ls s3://orders/ --recursive --profile east')]);
  const n4 = beat('n4');
  for (const [ms, ...texts] of CUES.keys) { await n4.at(ms); await hit(...texts); }
  d.mark('see-keys');
  await n4.said;

  // --- 4. The AWS command line -----------------------------------------------------------------------------------
  const point = cmd(`export AWS_ENDPOINT_URL=${endpoint}`);
  const [buckets, west, east] = await listings;
  must(String(buckets.out.split('\n').map((l) => l.split(' ').pop())) === 'orders,product-manuals,products', `the buckets (${buckets.out})`);
  must(String(keysIn(west)) === 'invoice/1,invoice/3', `west's invoices (${west.out})`);
  must(String(keysIn(east)) === 'invoice/2', `east's invoice (${east.out})`);
  await cut(terminal(point));
  const n5 = beat('n5');
  await n5.at(CUES.point);
  await term(point);
  await hit(endpoint);
  await n5.at(CUES.ls);
  await term(point, cmd(buckets.cmd));
  await d.sleep(900);
  await term(point, ...ran(buckets));
  for (const [ms, ...texts] of CUES.buckets) { await n5.at(ms); await hit(...texts); }
  d.mark('see-buckets');
  await n5.said;
  await cut(terminal(cmd(west.cmd)));
  const n6 = beat('n6');
  await n6.at(CUES.west);
  await term(cmd(west.cmd));
  await hit('--profile west');
  await n6.at(CUES.invoices);
  await term(...ran(west));
  await hit('invoice/1', 'invoice/3');
  d.mark('see-west');
  await n6.said;
  const n7 = beat('n7');
  await n7.at(CUES.east);
  await term(...ran(west), cmd(east.cmd));
  await hit('--profile east');
  await n7.at(CUES.invoice2);
  await term(...ran(west), ...ran(east));
  await hit('invoice/2');
  d.mark('see-east');
  await n7.at(CUES.rule);
  await cut(async () => { await config(); await hit('tenant-filter: region'); });
  await n7.said;

  // --- 5. The same file ----------------------------------------------------------------------------------------------
  const got = await aws('s3 cp s3://orders/invoice/1 invoice-1.pdf --no-progress --profile west');
  const sums = await stage.act('sh', {cmd: `md5sum invoice-1.pdf ${folder}/orders/invoice/1_*.pdf`});
  const one = await stage.act('stored', {id: 1});
  const hashes = sums.out.split('\n').map((l) => l.split(' ')[0]);
  must(hashes.length === 2 && hashes[0] === hashes[1] && hashes[0] === one.etag && hashes[0] === one.made, `the download is the file (${sums.out})`);
  await cut(small(cmd(got.cmd)));
  const n8 = beat('n8');
  await n8.at(CUES.download);
  await term(...ran(got));
  await hit('--profile west');
  await n8.at(CUES.open);
  await cut(() => show(at('/pdf?id=1&note=downloaded'), () => document.getElementById('pdf')?.naturalWidth === 900));
  d.mark('see-pdf');
  await n8.at(CUES.sum);
  await cut(small(...ran(sums)));
  await n8.at(CUES.match);
  // Both lines are one text on the page: mark the same sum in each.
  await cf().evaluate((h) => {
    const text = [...document.querySelectorAll('.out')].pop().firstChild;
    const ranges = [text.data.indexOf(h), text.data.lastIndexOf(h)].map((i) => { const r = new Range(); r.setStart(text, i); r.setEnd(text, i + h.length); return r; });
    CSS.highlights.set('hit', new Highlight(...ranges));
  }, hashes[0]);
  d.mark('see-sums');
  await n8.said;

  // --- 6. An upload ---------------------------------------------------------------------------------------------------------
  await cut(() => show(at('/pdf?id=4&note=for+order+4'), () => document.getElementById('pdf')?.naturalWidth === 900));
  const n9 = beat('n9');
  d.mark('see-invoice-4');
  await n9.at(CUES.writes);
  await cut(async () => { await config(); await hit('EnableWrites'); });
  await n9.at(CUES.upload);
  const put = 's3api put-object --bucket orders --key invoice/4 \\\n  --body invoice-4.pdf --content-type application/pdf --profile west';
  await cut(small(cmd(`aws ${put}`)));
  const up = await aws(put);
  const four = await stage.act('stored', {id: 4});
  must(up.out.includes(four.etag) && four.etag === four.made && four.etag === four.onDisk && four.size > 550 && four.size < 650, `order 4 has its file (${up.out} ${JSON.stringify(four)})`);
  await term(...ran(up));
  await hit('--profile west', 'invoice/4');
  d.mark('see-upload');
  // Asked here, shown two scenes on: rclone takes its time to start.
  const folderCopy = (async () => [await stage.act('rclone', {args: 'copy shop:orders/invoice invoices'}), await stage.act('sh', {cmd: 'file invoices/*'})])();
  await n9.at(CUES.stored);
  await cut(async () => { await orders(); await lit([4], null, 'new'); });
  await d.sleep(300);
  d.mark('see-order4-after');
  await n9.said;
  await d.hold("payoff: order 4's row has its file", 500);

  // --- 7. rclone --------------------------------------------------------------------------------------------------------
  const [copied, filled] = await folderCopy;
  must(filled.out.split('\n').length === 3 && filled.out.split('\n').every((l, i) => l.startsWith(`invoices/${[1, 3, 4][i]}: PDF document`)), `rclone filled the folder (${filled.out})`);
  // Asked here, shown in the last scene: the command line takes its time to start.
  const limits = Promise.all([
    aws('s3api put-object --bucket orders --key invoice/6 \\\n  --body invoice-4.pdf --content-type application/pdf --profile west', {refused: true}),
    aws('s3api create-multipart-upload --bucket orders --key invoice/4 --profile west', {refused: true}),
  ]);
  await cut(() => show(at('/rclone.conf'), () => typeof window.hit === 'function'));
  const n10 = beat('n10');
  for (const [ms, ...texts] of CUES.conf) { await n10.at(ms); await hit(...texts); }
  d.mark('see-conf');
  await n10.at(CUES.copy);
  await cut(terminal(cmd(copied.cmd)));
  await n10.at(CUES.folder);
  await term(cmd(copied.cmd), ...ran(filled));
  await hit('invoices/1', 'invoices/3', 'invoices/4');
  d.mark('see-rclone');
  await n10.said;

  // --- 8. The limits -----------------------------------------------------------------------------------------------------------
  const [noRow, parts] = await limits;
  must(/NoSuchKey/.test(noRow.out) && (await stage.act('stored', {id: 4})).orders === 5, `no row, no file (${noRow.out})`);
  must(/NotImplemented/.test(parts.out), `no multipart (${parts.out})`);
  const said = (r) => [cmd(r.cmd), {t: 'out', s: r.out.trim()}];
  await cut(small(cmd(noRow.cmd)));
  const n11 = beat('n11');
  await n11.at(300);
  await term(cmd(noRow.cmd));
  await hit('invoice/6');
  await n11.at(CUES.row);
  await term(...said(noRow));
  await hit('invoice/6', 'The specified key does not exist');
  await n11.at(CUES.multipart);
  await term(...said(noRow), ...said(parts));
  await hit('multipart-upload', 'NotImplemented');
  d.mark('see-limits');
  await n11.said;
  await d.sleep(600);

  d.mark('tagline');
}
