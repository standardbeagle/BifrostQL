// A local stand-in for the shop's warehouse system: it receives BifrostQL's
// webhook, checks the signature and remembers the keys it has seen. It books
// nothing.
//
//   node warehouse.mjs
//
// From the environment: WAREHOUSE_PORT, WEBHOOK_SECRET, and KEYS_FILE, where the
// keys outlive a restart. SIGUSR2 makes it keep the next event but hang up
// before it answers, as a crash at the wrong moment would.
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';

const {WAREHOUSE_PORT: port, WEBHOOK_SECRET: secret, KEYS_FILE: file} = process.env;
const seen = new Set(fs.existsSync(file) ? fs.readFileSync(file, 'utf8').split('\n').filter(Boolean) : []);
const now = () => new Date().toISOString().slice(11, 23);
let hangUp = false;
// What a caller sent, kept on its line of the log.
const plain = (v) => String(v).replace(/[\r\n]/g, ' ');

const verified = (raw, header = '') => {
  const ours = Buffer.from(`sha256=${crypto.createHmac('sha256', secret).update(raw).digest('hex')}`);
  return header.split(',').map((s) => Buffer.from(s.trim())).some((s) => s.length === ours.length && crypto.timingSafeEqual(s, ours));
};

const server = http.createServer(async (req, res) => {
  if (req.method !== 'POST') return res.end('up');
  const parts = [];
  for await (const c of req) parts.push(c);
  const raw = Buffer.concat(parts);
  const at = `${now()} POST ${plain(req.url)}`;
  if (!verified(raw, req.headers['x-bifrost-signature'])) {
    console.log(`${at}\n  bad signature, 401`);
    return res.writeHead(401).end();
  }
  const key = req.headers['idempotency-key'];
  const {data} = JSON.parse(raw);
  const head = `${at}\n  key ${plain(key)}  id ${plain(data.id)}  status ${plain(data.status)}\n  signature verified`;
  if (seen.has(key)) {
    console.log(`${head}\n  seen before, skipped, 200`);
    return res.end();
  }
  seen.add(key);
  fs.appendFileSync(file, `${key}\n`);
  if (hangUp) {
    hangUp = false;
    console.log(`${head}, kept\n  hung up before answering`);
    return req.socket.destroy();
  }
  console.log(`${head}, 200`);
  return res.end();
});

process.on('SIGUSR2', () => { hangUp = true; console.log('will hang up on the next event'); });
process.on('SIGTERM', () => { console.log(`${now()} stopped`); process.exit(0); });
server.listen(Number(port), '127.0.0.1', () => console.log(`${now()} listening on ${port}`));
