// Upstream for s3-files: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// Off camera it builds the S3 host (hosts/S3FilesHost), creates the Shop
// database (the quickstart film's shop.sql plus db/files.sql), makes one access
// key per region, writes an invoice PDF for orders 1 to 3 and attaches each to
// its row through BifrostQL's own upload (and one photo and one manual).
// Order 4's PDF waits on the desk.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {devToken, gql, runUpstream} from '../../stage/stage.mjs';
import {codePage, settingsPage, terminalPage} from '../../stage/console-page.mjs';
import {clients, drawPdf, invoicePdf, md5} from './files.mjs';
import {exportPage, large, ordersPage, pdfPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5421), host: 5422};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/S3FilesHost';
const FOLDER = '/tmp/shop-files'; // on screen in the settings and in md5sum; this take's own, removed at its end
const RULES = [
  `:root { storage: \`bucket:${FOLDER};provider:local\` }`,
  'dbo.orders { tenant-filter: region }',
  'dbo.orders.invoice { file: `type:document;accept:application/pdf` }',
  'dbo.products.photo { file: `type:image;accept:image/png` }',
  'dbo.product_manuals.manual { file: `type:document` }',
];
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)
const REGIONS = ['west', 'east'];
const UPLOAD = 'mutation($table: String!, $column: String!, $id: String!, $file: Upload, $name: String, $type: String) { _fileUpload(table: $table, column: $column, recordId: $id, file: $file, filename: $name, contentType: $type) { __typename } }';

await runUpstream('s3-files', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const fresh = (dir) => { fs.rmSync(dir, {recursive: true, force: true}); fs.mkdirSync(dir, {recursive: true}); return dir; };
  fresh(FOLDER);
  process.on('exit', () => fs.rmSync(FOLDER, {recursive: true, force: true}));
  const desk = fresh(path.join(WORK, 'desk'));

  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'files.sql')]});
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));

  const keys = Object.fromEntries(REGIONS.map((r) => [r, {id: `AKIA${crypto.randomBytes(8).toString('hex').toUpperCase()}`, secret: crypto.randomBytes(30).toString('base64url')}]));
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const as = (region) => ({Authorization: `Bearer ${devToken({sub: region, issuer: bearer.Issuer, audience: bearer.Audience, key: signingKey, claims: {[TENANT_CLAIM]: region}})}`});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: RULES, project: HOST,
    settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}, S3: {Enabled: true, EnableWrites: true},
      AccessKeys: Object.fromEntries(REGIONS.map((r) => [r, keys[r].id]))},
    env: {JwtSettings__Bearer__SigningKey: signingKey, ...Object.fromEntries(REGIONS.map((r) => [`AccessKeySecrets__${r}`, keys[r].secret]))},
    readyHeaders: as('west')});

  // Each invoice says what its order says in SQL Server.
  const pdfs = Object.fromEntries(rows(`SELECT o.id, c.name, STRING_AGG(CONCAT(i.quantity, ' x ', p.name), ', ') WITHIN GROUP (ORDER BY i.id), SUM(i.quantity * p.price)
    FROM orders o JOIN customers c ON c.id = o.customer_id JOIN order_items i ON i.order_id = o.id JOIN products p ON p.id = i.product_id
    GROUP BY o.id, c.name ORDER BY o.id;`).map(([id, who, items, total]) => [id, invoicePdf([`Invoice ${id}`, who, items, total])]));
  const attach = (region, table, column, id, file, name, type = 'application/pdf') => gql(host.graphql, UPLOAD, {table, column, id, file: file.toString('base64'), name, type}, as(region));
  for (const [id, region] of [['1', 'west'], ['2', 'east'], ['3', 'west']]) {
    await attach(region, 'orders', 'invoice', id, pdfs[id], `invoice-${id}.pdf`);
  }
  const manual = invoicePdf(['Trail tent setup', 'Peg out the corners', 'Raise the poles']);
  const label = path.join(WORK, 'tent.pdf');
  fs.writeFileSync(label, invoicePdf(['Trail tent']));
  await attach('west', 'product_manuals', 'manual', '1', manual, 'tent-setup.pdf');
  await attach('west', 'products', 'photo', '1', drawPdf(label), 'tent.png', 'image/png');
  fs.writeFileSync(path.join(desk, 'invoice-4.pdf'), pdfs[4]);

  const endpoint = `${host.url}/s3`;
  const {aws, rclone, inDesk, rcloneConf} = clients({home: fresh(path.join(WORK, 'home')), desk, endpoint, keys});
  stage.actions.aws = ({args, refused}) => aws(args, {refused});
  stage.actions.rclone = ({args}) => rclone(args);
  stage.actions.sh = ({cmd}) => inDesk(cmd);
  const pointer = (id) => rows(`SELECT JSON_VALUE(invoice, '$.FileKey'), JSON_VALUE(invoice, '$.Size'), JSON_VALUE(invoice, '$.ETag') FROM orders WHERE id = ${Number(id)};`)[0];
  // What SQL Server's row says about an order's file, and the file itself.
  stage.actions.stored = ({id}) => {
    const [file, size, etag] = pointer(id);
    return {file, size: Number(size), etag, onDisk: file === 'NULL' ? null : md5(fs.readFileSync(path.join(FOLDER, file))), made: md5(pdfs[id]), orders: Number(rows('SELECT COUNT(*) FROM orders;')[0][0])};
  };

  stage.routes['/orders'] = async () => ({body: ordersPage({folder: FOLDER,
    orders: rows(`SELECT o.id, c.name, o.region, o.status, ISNULL(JSON_VALUE(o.invoice, '$.FileKey'), 'NULL') FROM orders o JOIN customers c ON c.id = o.customer_id ORDER BY o.id;`),
    files: fs.readdirSync(path.join(FOLDER, 'orders', 'invoice')).sort().map((f) => ({name: `orders/invoice/${f}`, size: fs.statSync(path.join(FOLDER, 'orders', 'invoice', f)).size}))})});
  stage.routes['/export'] = async () => ({body: exportPage()});
  // The host's own appsettings.json, the parts this film is about; the key ids masked (their secrets are not in it).
  stage.routes['/config'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (!RULES.every((r) => file.BifrostQL.Metadata.includes(r))) throw new Error("the host's appsettings.json has not all the rules");
    return {body: large(settingsPage('appsettings.json', 'the BifrostQL host', {BifrostQL: {Metadata: file.BifrostQL.Metadata}, S3: file.S3,
      AccessKeys: Object.fromEntries(Object.keys(file.AccessKeys).map((r) => [r, '••••••••••••']))}, {mark: RULES}), 21, {pad: 14, line: 1.46})};
  };
  stage.routes['/rclone.conf'] = async () => ({body: large(codePage('rclone.conf', "Priya's rclone", rcloneConf.trim().split('\n').map((text) => ({n: null, text}))), 28)});
  stage.routes['/terminal'] = async () => ({body: large(terminalPage('Terminal'), 33)});
  stage.routes['/terminal-small'] = async () => ({body: large(terminalPage('Terminal'), 25)}); // for the long commands and errors
  stage.routes['/pdf'] = async (url) => { // one of the PDFs on the desk: the one aws left there, or order 4's
    const name = `invoice-${Number(url.searchParams.get('id'))}.pdf`;
    return {body: pdfPage(name, url.searchParams.get('note') || '', drawPdf(path.join(desk, name)))};
  };

  Object.assign(stage.state, {endpoint, folder: FOLDER});
  stage.serveFrame(PORTS.frame, {main: '/export', title: 'Shop'});
});
