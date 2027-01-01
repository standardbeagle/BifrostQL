// Upstream for s3-upload: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// Off camera it builds hosts/S3Host, creates the Shop database (the quickstart
// film's shop.sql plus db/video.sql), starts a real MinIO with this take's own
// keys (minio.mjs), and puts a counting proxy before the host and one before
// the store (counting-proxy.mjs). The browser reaches both only through them,
// and so does the host the store. The video files are made up for the take.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream, signedIn} from '../../stage/stage.mjs';
import {countingProxy} from './counting-proxy.mjs';
import {startMinio} from './minio.mjs';
import {configPage, deskPage, mapPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5611), host: 5612, shop: 5613, store: 5614, minio: 5615};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/S3Host';
const BUCKET = 'shop-videos';
const SIZE = 200_000_000, LIMIT = 262_144_000;
const RULES = [
  `:root { storage: \`bucket:${BUCKET};provider:s3;endpoint:http://127.0.0.1:${PORTS.store};pathstyle:true;maxSize:${LIMIT}\`; file-upload-store: dbo.file_uploads }`,
  `dbo.products.video { file: \`type:video;maxSize:${LIMIT};accept:video/mp4;upload:presigned\` }`,
  'dbo.file_uploads { visibility: hidden }',
];
// What lights up, in the order the voice names it: the rule and the words in it.
const LIT = [[[0, `bucket:${BUCKET}`]], [[0, `maxSize:${LIMIT}`]], [[1, 'dbo.products.video'], [1, 'accept:video/mp4']], [[1, 'upload:presigned']],
  [[2, 'dbo.file_uploads { visibility: hidden }'], [0, 'file-upload-store: dbo.file_uploads']]];

await runUpstream('s3-upload', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'video.sql')]});
  const read = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).trim();

  // The made-up files: an MP4's first bytes, then noise. The last one is one byte over the limit.
  const dir = path.join(WORK, 'files'), at = (name) => path.join(dir, name);
  fs.rmSync(dir, {recursive: true, force: true});
  fs.mkdirSync(dir, {recursive: true});
  stage.dbs.push({drop: () => fs.rmSync(dir, {recursive: true, force: true})}); // gone with the database, at the end of the take
  const body = Buffer.alloc(SIZE);
  crypto.randomFillSync(body, 0, 1e6);
  body.copy(body, 1e6, 0, 1e6);
  Buffer.from('000000186674797069736f6d0000020069736f6d69736f32', 'hex').copy(body);
  for (const f of ['trail-tent.mp4', 'camp-stove.mp4']) fs.writeFileSync(at(f), body);
  const sha256 = crypto.createHash('sha256').update(body).digest('hex');
  fs.writeFileSync(at('stove-long.mp4'), '');
  fs.truncateSync(at('stove-long.mp4'), LIMIT + 1);

  const minio = await startMinio(stage, {port: PORTS.minio, bucket: BUCKET});
  const shop = await countingProxy(PORTS.shop, PORTS.host), store = await countingProxy(PORTS.store, PORTS.minio);

  fs.cpSync(path.join(REPO, HOST, 'wwwroot'), path.join(WORK, 'host', 'wwwroot'), {recursive: true});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {sam: {roles: ['clerk']}}});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: RULES, project: HOST,
    settings: people.host.settings, env: {...people.host.env, ...minio.env}, readyHeaders: people.headers.sam});
  const graphql = async (query) => (await fetch(host.graphql, {method: 'POST', headers: {'Content-Type': 'application/json', ...people.headers.sam}, body: JSON.stringify({query})})).json();

  const both = (c) => c.toServer + c.toClient;
  stage.actions.counters = () => ({bifrost: both(shop.counts().browser), store: both(store.counts().browser), server: both(store.counts().server),
    sent: store.counts().browser.toServer, received: store.counts().browser.toClient, puts: store.puts()});
  stage.actions.reset = () => { shop.reset(); store.reset(); };
  stage.actions.hold = () => store.hold();
  stage.actions.release = () => store.release();
  stage.actions.preflight = () => store.preflight() ?? {};
  stage.actions.cut = ({after}) => store.cutAfter(after);
  stage.actions.mend = () => store.mend();
  stage.actions.session = () => ({token: people.tokens.sam});
  stage.actions.graphql = ({query}) => graphql(query);
  stage.actions.sql = ({sql}) => ({out: read(sql)});
  stage.actions.bucket = async () => ({objects: await minio.objects(), unfinished: await minio.unfinished()});
  // The uploads BifrostQL has on record, and whether one of them holds the token itself.
  stage.actions.uploads = ({token = ''} = {}) => ({rows: read('SELECT original_name, size, content_type, IIF(used_at IS NULL, \'pending\', \'used\') FROM file_uploads ORDER BY created_at;').split('\n').filter((l) => l.trim()).map((l) => l.trim().split('\t')),
    plain: !!token && read('SELECT * FROM file_uploads;').includes(token)});
  // One address, tried with a wrong length and a wrong type, then as asked. It leaves nothing behind.
  stage.actions.locked = async () => {
    const answer = await graphql('mutation { _fileUploadTarget(table: "products", column: "video", recordId: "3", filename: "x.mp4", contentType: "video/mp4", size: 10) { uploadUrl method headers } }');
    if (answer.errors) throw new Error(answer.errors[0].message);
    const t = answer.data._fileUploadTarget;
    const send = async (n, more) => (await fetch(t.uploadUrl, {method: t.method, headers: {...t.headers, ...more}, body: Buffer.alloc(n)})).status;
    const out = {length: await send(11), type: await send(10, {'Content-Type': 'text/html'}), right: await send(10)};
    await minio.remove(decodeURIComponent(new URL(t.uploadUrl).pathname).slice(BUCKET.length + 2));
    db.sql('DELETE FROM file_uploads;');
    return out;
  };

  stage.routes['/map'] = async () => ({body: mapPage('trail-tent.mp4')});
  stage.routes['/desk'] = async () => ({body: deskPage()});
  // The rules in the host's own appsettings.json.
  stage.routes['/config'] = async () => {
    const text = fs.readFileSync(host.appsettings, 'utf8');
    if (Object.values(minio.env).some((v) => text.includes(v))) throw new Error("the store's keys are in appsettings.json");
    return {body: configPage(JSON.parse(text).BifrostQL.Metadata, LIT, "S3 provider: from BifrostQL's source, not on NuGet yet")};
  };

  Object.assign(stage.state, {shop: `http://127.0.0.1:${PORTS.shop}`, size: SIZE, limit: LIMIT, sha256,
    files: {tent: at('trail-tent.mp4'), stove: at('camp-stove.mp4'), long: at('stove-long.mp4')},
    cors: fs.readFileSync(path.join(here, 'cors-rule.json'), 'utf8').trimEnd()});
  stage.serveFrame(PORTS.frame, {main: '/desk', title: 'Shop'});
});
