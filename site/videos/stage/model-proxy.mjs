#!/usr/bin/env node
// Lets a host on the render runner call a real model without the model key
// leaving this machine:
//
//   beaglectl secret run OPENROUTER_API_KEY -- node site/videos/stage/model-proxy.mjs [port]
//
// An HTTPS proxy on 127.0.0.1 that takes only POST /v1/messages, checks this
// run's token, puts the real key in its place and forwards to OpenRouter's
// Anthropic-compatible endpoint. An ssh -R tunnel (loopback to loopback) makes
// it reachable on the runner; the runner gets the certificate and the token,
// both made per run, in ~/work/scratch/bifrost-videos/model-proxy (mode 700),
// and they are deleted when the proxy ends. modelAccess() in stage.mjs reads them.
import crypto from 'node:crypto';
import fs from 'node:fs';
import https from 'node:https';
import os from 'node:os';
import path from 'node:path';
import {execFileSync, spawn} from 'node:child_process';

const KEY = process.env.OPENROUTER_API_KEY;
if (!KEY) { console.error('OPENROUTER_API_KEY is not set: run under beaglectl secret run OPENROUTER_API_KEY --'); process.exit(2); }
const H = process.env.BIFROST_VIDEO_HOST || 'build3';
const PORT = Number(process.argv[2] || 5440);
const RDIR = 'work/scratch/bifrost-videos/model-proxy';
const MAX_BODY = 8 << 20, MAX_CONNECTIONS = 8, TIMEOUT_MS = 180000;

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'model-proxy-'));
const [keyFile, crtFile] = [path.join(dir, 'proxy.key'), path.join(dir, 'proxy.crt')];
execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=localhost',
  '-addext', 'subjectAltName=DNS:localhost,IP:127.0.0.1', '-keyout', keyFile, '-out', crtFile], {stdio: 'ignore'});
const token = crypto.randomBytes(24).toString('base64url');
const expected = Buffer.from(`Bearer ${token}`);
const allowed = (req) => {
  const got = Buffer.from(req.headers.authorization || (req.headers['x-api-key'] ? `Bearer ${req.headers['x-api-key']}` : ''));
  return got.length === expected.length && crypto.timingSafeEqual(got, expected);
};

const server = https.createServer({key: fs.readFileSync(keyFile), cert: fs.readFileSync(crtFile)}, async (req, res) => {
  const fail = (code, message) => { res.writeHead(code, {'Content-Type': 'application/json'}); res.end(JSON.stringify({type: 'error', error: {type: 'proxy', message}})); };
  if (req.method !== 'POST' || new URL(req.url, 'https://x').pathname !== '/v1/messages') return fail(404, 'only POST /v1/messages');
  if (!allowed(req)) return fail(401, 'bad token');
  const chunks = []; let size = 0;
  try {
    for await (const c of req) { size += c.length; if (size > MAX_BODY) return fail(413, 'body too large'); chunks.push(c); }
    const t0 = Date.now();
    const up = await fetch('https://openrouter.ai/api/v1/messages', {method: 'POST', body: Buffer.concat(chunks), signal: AbortSignal.timeout(TIMEOUT_MS),
      headers: {'Content-Type': 'application/json', Authorization: `Bearer ${KEY}`, 'anthropic-version': req.headers['anthropic-version'] || '2023-06-01'}});
    res.writeHead(up.status, {'Content-Type': up.headers.get('content-type') || 'application/json'});
    for await (const c of up.body) res.write(c);
    res.end();
    console.log(`model call: HTTP ${up.status}, ${size} bytes in, ${Date.now() - t0} ms`);
  } catch (e) { console.log('model call failed:', e.message); if (!res.headersSent) fail(502, 'the model did not answer'); else res.destroy(); }
});
server.maxConnections = MAX_CONNECTIONS;
server.requestTimeout = 30000;
server.headersTimeout = 10000;
server.listen(PORT, '127.0.0.1', () => {
  execFileSync('ssh', [H, `mkdir -p ${RDIR} && chmod 700 ${RDIR} && cat > ${RDIR}/proxy.crt`], {input: fs.readFileSync(crtFile)});
  execFileSync('ssh', [H, `umask 077; cat > ${RDIR}/token`], {input: token});
  const tunnel = spawn('ssh', ['-N', '-o', 'ExitOnForwardFailure=yes', '-o', 'ServerAliveInterval=30', '-R', `127.0.0.1:${PORT}:127.0.0.1:${PORT}`, H], {stdio: 'inherit'});
  const end = (code) => {
    tunnel.removeAllListeners('exit'); tunnel.kill();
    try { execFileSync('ssh', [H, `rm -f ${RDIR}/token ${RDIR}/proxy.crt`]); } catch { /* the token is dead without this proxy */ }
    fs.rmSync(dir, {recursive: true, force: true});
    process.exit(code);
  };
  tunnel.on('exit', (c) => { console.error('tunnel ended', c); end(1); });
  for (const s of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.on(s, () => end(0));
  console.log(`model proxy ready on ${H} 127.0.0.1:${PORT}`);
});
