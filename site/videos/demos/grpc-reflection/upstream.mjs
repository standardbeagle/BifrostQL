// Upstream for grpc-reflection: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it fetches the two clients (grpc.mjs), builds the film's host
// (hosts/GrpcReflectionHost), creates the Shop database from the quickstart
// film's shop.sql, makes this take's token key, and has the host save its field
// numbers in grpc-manifest.json. The film's host then starts with that file.
//
// On camera: grpcurl, protoc, the Python client, the column, and the restart.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {devToken, REPO, runUpstream} from '../../stage/stage.mjs';
import {clients, prepare, run} from './grpc.mjs';
import {buildPage, changePage, clientPage, describePage, listPage, oldClientPage, ordersPage, pathPage, setupPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5381), host: 5382, grpc: 5090}; // 5090 is in Program.cs
const WORK = path.join(here, 'out', '.work', 'stage'), LIB = path.join(here, 'out', '.work', 'grpcio-tools');
const HOST = 'site/videos/hosts/GrpcReflectionHost';
const RULE = 'dbo.orders { tenant-filter: region }';
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)
const ADD = "ALTER TABLE dbo.orders ADD channel NVARCHAR(20) NOT NULL DEFAULT 'web';";

await runUpstream('grpc-reflection', WORK, async (stage) => {
  prepare(LIB);
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});
  // SQL Server's own rows, no BifrostQL in between.
  const orders = (...columns) => ({columns, rows: db.sql(`SET NOCOUNT ON;\nSELECT ${columns.join(', ')} FROM dbo.orders ORDER BY id;\nGO\n`)
    .split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'))});

  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const tokens = Object.fromEntries(['west', 'east'].map((l) => [l, devToken({sub: l, issuer: bearer.Issuer, audience: bearer.Audience, key: signingKey, claims: {[TENANT_CLAIM]: l}})]));
  const manifestFile = path.join(WORK, 'host', 'grpc-manifest.json');
  fs.rmSync(manifestFile, {force: true});
  const env = {JwtSettings__Bearer__SigningKey: signingKey};
  const start = () => stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [RULE], project: HOST, ports: [PORTS.grpc],
    settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}}, env, readyHeaders: {Authorization: `Bearer ${tokens.west}`}});

  // The same program, asked to save the field numbers; then the film's host, which reads them.
  const host = await start();
  const saved = await run('dotnet', [path.join(REPO, HOST, 'bin/Debug/net10.0/GrpcReflectionHost.dll'), 'grpc-manifest', '--contentRoot', path.join(WORK, 'host')],
    {env: {...env, ASPNETCORE_ENVIRONMENT: 'Development', DOTNET_NOLOGO: '1'}});
  if (saved.status !== 0 || !fs.existsSync(manifestFile)) throw new Error(`the host did not save its manifest: ${saved.out}${saved.err}`);
  await start();

  // Priya's folder: the client, and nothing built yet.
  const packing = path.join(WORK, 'packing');
  fs.rmSync(packing, {recursive: true, force: true});
  fs.mkdirSync(packing, {recursive: true});
  fs.copyFileSync(path.join(here, 'client', 'client.py'), path.join(packing, 'client.py'));
  const ask = clients({tokens, dir: packing, lib: LIB});
  const warm = await ask.shell('west', 'python -c "import grpc, grpc_tools.protoc"');
  if (warm.status !== 0) throw new Error(`grpcio-tools does not load: ${warm.err}`);

  stage.actions.grpcurl = ({user = 'west', args}) => ask.grpcurl(user, args);
  stage.actions.shell = ({command}) => ask.shell('west', command);
  stage.actions.orders = ({columns}) => orders(...columns);
  // Every file the client runs from: its hash and when it was written.
  stage.actions.built = () => Object.fromEntries(fs.readdirSync(packing).sort().map((f) => {
    const file = path.join(packing, f);
    return [f, `${crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex')} ${fs.statSync(file).mtimeMs}`];
  }));
  stage.actions['add-column'] = () => { db.sql(`${ADD}\nGO\n`); return {cmd: ADD}; };
  // A real stop and start, with the manifest file left as it was saved.
  const manifestText = fs.readFileSync(manifestFile, 'utf8');
  const pid = () => stage.procs.get('host').child.pid;
  stage.actions.restart = async () => {
    const from = pid(), t0 = Date.now();
    await start();
    if (pid() === from) throw new Error('the host did not restart');
    if (fs.readFileSync(manifestFile, 'utf8') !== manifestText) throw new Error('the manifest changed during the restart');
    const listening = stage.logTail('host', 40).map((l) => l.trim()).find((l) => l.startsWith('Now listening') && l.endsWith(`:${PORTS.grpc}`));
    if (!listening) throw new Error(`the host does not say it listens on ${PORTS.grpc}`);
    return {ms: Date.now() - t0, listening};
  };

  stage.routes['/path'] = async () => ({body: pathPage(orders('id', 'customer_id', 'region', 'status'))});
  stage.routes['/orders'] = async () => ({body: ordersPage(orders('id', 'region', 'status'))});
  for (const [route, page] of Object.entries({setup: setupPage, list: listPage, describe: describePage, build: buildPage, client: clientPage, change: changePage, old: oldClientPage}))
    stage.routes[`/${route}`] = async () => ({body: page()});

  // Program.cs's BifrostQL lines, the host's own rule, and the manifest's ordersRow, as they are in the files.
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8').replace(/\r/g, '').split('\n');
  const lineOf = (needle) => { const i = program.findIndex((l) => l.includes(needle)); if (i < 0) throw new Error(`Program.cs no longer has ${needle}`); return i; };
  const settings = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
  if (String(settings.BifrostQL.Metadata) !== RULE || settings.ConnectionStrings.bifrost !== db.conn) throw new Error("the host's appsettings.json is not the film's");
  const manifestLines = manifestText.replace(/\r/g, '').split('\n');
  const from = manifestLines.findIndex((l) => l.includes('"ordersRow"')), to = manifestLines.findIndex((l, i) => i > from && l.includes('"reserved"'));
  if (from < 0 || to < from) throw new Error('the manifest has no ordersRow');
  const claims = JSON.parse(Buffer.from(tokens.west.split('.')[1], 'base64url').toString('utf8'));
  Object.assign(stage.state, {
    program: [...program.slice(lineOf('AddBifrostQL('), lineOf('app.UseBifrostQL()') + 1), program[lineOf('MapBifrostGrpcAsync')]],
    rule: RULE, grpc: PORTS.grpc, manifest: manifestLines.slice(from, to).map((l) => l.replace(/^ {4}/, '')),
    numbers: Object.fromEntries(Object.entries(JSON.parse(manifestText).messages.ordersRow.fields).map(([k, v]) => [k, v.number])),
    claims: {sub: claims.sub, [TENANT_CLAIM]: claims[TENANT_CLAIM]}, client: fs.readFileSync(path.join(packing, 'client.py'), 'utf8').trimEnd().split('\n'),
  });
  stage.serveFrame(PORTS.frame, {main: '/path', title: 'Shop'});
});
