// The front doors of a BifrostQL host, for a film that opens them with real
// clients: this take's certificate and login secrets, and one process per
// command.
//
//   psql       the runner's own psql, over TLS
//   redis-cli  from the redis:7-alpine image, on the runner's network, over TLS
//   curl       the OData feed over HTTPS, HTTP Basic (the password read from stdin)
//
// The secrets are made per take and reach the host and the clients only
// through their environment or stdin, never an argument or the screen.
// A command shows as a person signed in would type it: TLS and login options
// left off, the address the real one, everything it printed left as it was.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync, spawnSync} from 'node:child_process';

const REDIS_IMAGE = 'redis:7-alpine';

// This take's self-signed certificate, localhost and 127.0.0.1, a day long:
// {crt, pfx, password}, the first two as paths in `dir`.
export function takeCertificate(dir) {
  fs.mkdirSync(dir, {recursive: true});
  const password = crypto.randomBytes(16).toString('hex');
  const [key, crt, pfx] = ['doors.key', 'doors.crt', 'doors.pfx'].map((f) => path.join(dir, f));
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=localhost',
    '-addext', 'subjectAltName=DNS:localhost,IP:127.0.0.1', '-keyout', key, '-out', crt], {stdio: 'ignore'});
  execFileSync('openssl', ['pkcs12', '-export', '-inkey', key, '-in', crt, '-out', pfx, '-passout', 'env:PFX_PASSWORD'],
    {stdio: 'ignore', env: {...process.env, PFX_PASSWORD: password}});
  return {crt, pfx, password};
}

// A secret per login, by its name.
export const loginSecrets = (logins) => Object.fromEntries(logins.map((l) => [l, crypto.randomBytes(18).toString('base64url')]));

// One command of a real client: {cmd, out}, `cmd` as the film shows it and
// `out` as the client printed it. A client that fails stops the take.
export function runClient(cmd, bin, args, {env = {}, input} = {}) {
  const r = spawnSync(bin, args, {encoding: 'utf8', input, timeout: 20000, env: {...process.env, ...env}});
  if (r.status !== 0) throw new Error(`${cmd}: exit ${r.status} ${(r.stderr || r.error?.message || '').slice(0, 400)}`);
  return {cmd, out: r.stdout.replace(/\s+$/, '')};
}

// The same for a command the server refuses: `out` is the client's own error.
export function runRefused(cmd, bin, args, {env = {}} = {}) {
  const r = spawnSync(bin, args, {encoding: 'utf8', timeout: 20000, env: {...process.env, ...env}});
  if (r.status === 0 || !r.stderr) throw new Error(`${cmd}: expected a refusal, got exit ${r.status}`);
  return {cmd, out: r.stderr.replace(/\s+$/, '')};
}

// How psql names the Postgres door; its password is in PGPASSWORD.
export const psqlTo = (port, user) => `host=127.0.0.1 port=${port} user=${user} dbname=bifrost sslmode=require`;

export const psql = ({port, secrets, run = runClient}) => (user, sql) => run(sql, 'psql',
  [psqlTo(port, user), '-X', '-P', 'pager=off', '-c', sql],
  {env: {PGPASSWORD: secrets[user]}});

export function redisCli({port, crt, secrets}) {
  spawnSync('docker', ['image', 'inspect', REDIS_IMAGE], {stdio: 'ignore'}).status === 0 || execFileSync('docker', ['pull', '-q', REDIS_IMAGE]);
  return (user, command) => runClient(command, 'docker',
    ['run', '--rm', '-i', '--network', 'host', '-e', 'REDISCLI_AUTH', '-v', `${crt}:/doors.crt:ro`, REDIS_IMAGE,
      'redis-cli', '--no-raw', '--tls', '--cacert', '/doors.crt', '-h', '127.0.0.1', '-p', String(port), '--user', user, ...command.split(' ')],
    {env: {REDISCLI_AUTH: secrets[user]}});
}

// `url`: the feed's root. The answer's rows come parsed too.
export const odataCurl = ({url, crt, secrets}) => (user, query) => {
  const r = runClient(`curl -u ${user} '${url}/${query}'`, 'curl',
    ['-sS', '--fail-with-body', '--cacert', crt, '-K', '-', `${url}/${query}`], {input: `user = "${user}:${secrets[user]}"\n`});
  return {...r, rows: JSON.parse(r.out).value};
};
