// A real MinIO for one take, standing in for Amazon S3: the pinned image, on
// 127.0.0.1 only, with keys made for this take that reach it through its
// environment. Nothing is configured on it but the one bucket.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {portFree} from '../../stage/stage.mjs';

// The image of docker-compose.test.yml.
const IMAGE = 'bitnamilegacy/minio:2025.7.23-debian-12-r5@sha256:6dabb4a2088c9a79908de3bc05f4586c23ad2182c8908e7e3acbf61c1467fb20';

export async function startMinio(stage, {port, bucket}) {
  const key = {id: `shop${crypto.randomBytes(8).toString('hex')}`, secret: crypto.randomBytes(24).toString('hex')};
  // A take that was killed leaves its container's id here; only that container is stopped.
  const cid = path.join(stage.workDir, 'minio.cid');
  if (fs.existsSync(cid)) { spawnSync('docker', ['stop', fs.readFileSync(cid, 'utf8').trim()], {stdio: 'ignore'}); fs.rmSync(cid); }
  if (spawnSync('docker', ['image', 'inspect', IMAGE], {stdio: 'ignore'}).status !== 0) {
    const pull = spawnSync('docker', ['pull', '-q', IMAGE], {encoding: 'utf8', timeout: 300000});
    if (pull.status !== 0) throw new Error(`docker pull ${IMAGE}: ${pull.stderr}`);
  }
  await portFree(port);
  const url = `http://127.0.0.1:${port}`;
  // In the foreground: the stage's SIGTERM reaches the container through the docker client.
  await stage.spawn('minio', 'docker', ['run', '--rm', '--cidfile', cid, '--network', 'host', '--memory', '1g',
    '-e', 'MINIO_ROOT_USER', '-e', 'MINIO_ROOT_PASSWORD', '-e', 'MINIO_BROWSER=off', '--entrypoint', 'minio', IMAGE,
    'server', '/bitnami/minio/data', '--address', `127.0.0.1:${port}`], {
    env: {MINIO_ROOT_USER: key.id, MINIO_ROOT_PASSWORD: key.secret}, timeoutMs: 60000,
    ready: () => fetch(`${url}/minio/health/ready`).then((r) => r.ok, () => false)});

  const s3 = signedRequests(url, key);
  const made = await s3('PUT', `/${bucket}`);
  if (made.status !== 200) throw new Error(`the bucket was not made: HTTP ${made.status}`);
  const keysIn = (xml) => [...xml.matchAll(/<Key>([^<]*)<\/Key>(?:.*?<Size>(\d+)<\/Size>)?/gs)].map((m) => ({key: m[1], size: Number(m[2])}));
  const listed = async (query) => { const r = await s3('GET', `/${bucket}`, query); if (r.status !== 200) throw new Error(`the bucket was not listed: HTTP ${r.status}`); return keysIn(r.text); };
  return {
    env: {AWS_ACCESS_KEY_ID: key.id, AWS_SECRET_ACCESS_KEY: key.secret},
    objects: () => listed({'list-type': '2'}),
    unfinished: () => listed({uploads: ''}), // multi-part uploads nobody finished
    remove: (object) => s3('DELETE', `/${bucket}/${object}`),
  };
}

// Requests without a body, signed with AWS Signature Version 4.
function signedRequests(url, key) {
  const sha = (x) => crypto.createHash('sha256').update(x).digest('hex');
  const mac = (k, x) => crypto.createHmac('sha256', k).update(x).digest();
  const enc = (x) => encodeURIComponent(x).replace(/[!'()*]/g, (c) => '%' + c.charCodeAt(0).toString(16).toUpperCase());
  return async (method, pathname, query = {}) => {
    const now = new Date().toISOString().replace(/[-:]|\.\d{3}/g, ''), day = now.slice(0, 8);
    const uri = pathname.split('/').map(enc).join('/');
    const qs = Object.entries(query).map(([k, v]) => `${enc(k)}=${enc(v)}`).sort().join('&');
    const headers = {host: new URL(url).host, 'x-amz-content-sha256': sha(''), 'x-amz-date': now};
    const names = Object.keys(headers), scope = `${day}/us-east-1/s3/aws4_request`;
    const canon = [method, uri, qs, ...names.map((n) => `${n}:${headers[n]}`), '', names.join(';'), sha('')].join('\n');
    const signing = mac(mac(mac(mac(`AWS4${key.secret}`, day), 'us-east-1'), 's3'), 'aws4_request');
    const signature = mac(signing, `AWS4-HMAC-SHA256\n${now}\n${scope}\n${sha(canon)}`).toString('hex');
    const {host, ...send} = headers;
    const r = await fetch(`${url}${uri}${qs ? '?' + qs : ''}`, {method, headers: {...send,
      Authorization: `AWS4-HMAC-SHA256 Credential=${key.id}/${scope}, SignedHeaders=${names.join(';')}, Signature=${signature}`}});
    return {status: r.status, text: await r.text()};
  };
}
