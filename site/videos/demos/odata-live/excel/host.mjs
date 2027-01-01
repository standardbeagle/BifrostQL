// The BifrostQL host that Excel reads while its clips are recorded on Windows.
//
//   node site/videos/demos/odata-live/excel/host.mjs     until SIGTERM
//
// Everything listens on 127.0.0.1; `ssh -R 127.0.0.1:5000:127.0.0.1:5437` gives
// the Windows machine the feed on its own loopback, so plain http is enough
// (AllowCleartextBasicAuth, for a local try only). The logins' secrets are made
// per run and written to out/excel/logins.json (0600). POST /new-order on the
// control port inserts the film's order with SQL, GET /orders reads the table,
// and GET /asked lists what Excel requested.
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {devToken, runUpstream} from '../../../stage/stage.mjs';
import {loginSecrets, takeCertificate} from '../../../stage/doors.mjs';
import {hostOptions, NEW_ORDER} from './shop-host.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {host: 5437, control: 5438, pg: 5439, redis: 5435};
const WORK = path.join(here, '..', 'out', 'excel');
const LOGINS = ['west', 'east'];

await runUpstream('odata-excel', WORK, async (stage) => {
  stage.build({projects: ['site/videos/hosts/FrontDoorsHost']});
  const db = stage.database('sqlserver', 'excel', {schema: [path.join(here, '..', '..', 'quickstart', 'db', 'shop.sql')]});
  const cert = takeCertificate(path.join(WORK, 'cert')), secrets = loginSecrets(LOGINS);
  const host = await stage.startHost('host', hostOptions({db, ports: PORTS, secrets, cert, key: crypto.randomBytes(32).toString('hex'), devToken}));
  fs.writeFileSync(path.join(WORK, 'logins.json'), JSON.stringify(secrets), {mode: 0o600});

  const sql = (text) => db.sql(`SET NOCOUNT ON;\n${text}\nGO\n`);
  const answers = {
    'POST /new-order': () => { sql(NEW_ORDER); return sql('SELECT id, region, status FROM orders ORDER BY id;'); },
    'POST /reset': () => { sql("DELETE FROM orders WHERE id > 5;\nDBCC CHECKIDENT ('orders', RESEED, 5) WITH NO_INFOMSGS;"); return sql('SELECT id, region, status FROM orders ORDER BY id;'); },
    'GET /orders': () => sql('SELECT id, region, status FROM orders ORDER BY id;'),
    'GET /asked': () => stage.logTail('host', 400).filter((l) => /Request (starting|finished)/.test(l)).join('\n'),
  };
  http.createServer((q, r) => {
    const answer = answers[`${q.method} ${q.url}`];
    if (!answer) return r.writeHead(404).end();
    try { r.end(answer()); } catch (e) { r.writeHead(500).end(e.message); }
  }).listen(PORTS.control, '127.0.0.1');
  console.log('excel host ready', host.readyMs);
});
