// The film's two gRPC clients, one container per command on the runner's
// network: grpcurl, and a Python client that protoc builds from the contract.
//
// The login's bearer token reaches them through their environment. Commands run
// without blocking the stage, which serves the film's pages meanwhile.
import {execFile, execFileSync, spawnSync} from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const GRPCURL = 'fullstorydev/grpcurl:v1.9.3', PYTHON = 'python:3.12-slim', TOOLS = '1.86.1';
const ME = `${process.getuid()}:${process.getgid()}`;

// {status, out, err} of one command; a client that doesn't run at all stops the take.
export const run = (bin, args, {env = {}, cwd} = {}) => new Promise((done, fail) => {
  execFile(bin, args, {encoding: 'utf8', timeout: 60000, cwd, env: {...process.env, ...env}}, (e, out, err) => {
    if (e && typeof e.code !== 'number') return fail(new Error(`${bin}: ${e.message.slice(0, 300)}`));
    done({status: e ? e.code : 0, out: out.trimEnd(), err: err.trimEnd()});
  });
});

const python = (dir, lib, env = []) => ['run', '--rm', '--network', 'host', '--memory', '768m', '--user', ME, '-e', 'HOME=/tmp', '-e', 'PYTHONDONTWRITEBYTECODE=1',
  '-e', 'PYTHONPATH=/lib-py', ...env, '-v', `${lib}:/lib-py`, '-v', `${dir}:/w`, '-w', '/w', PYTHON];

// Everything that needs the network, before the film: both images, and
// grpcio-tools in `lib`, kept between takes.
export function prepare(lib) {
  for (const image of [GRPCURL, PYTHON]) {
    if (spawnSync('docker', ['image', 'inspect', image], {stdio: 'ignore'}).status !== 0) execFileSync('docker', ['pull', '-q', image], {timeout: 300000});
  }
  const marker = `.grpcio-tools-${TOOLS}`, next = `${lib}.next`;
  if (fs.existsSync(path.join(lib, marker))) return;
  fs.rmSync(next, {recursive: true, force: true});
  fs.mkdirSync(next, {recursive: true});
  execFileSync('docker', [...python(next, next), 'pip', 'install', '-q', '--disable-pip-version-check', '--target', '/lib-py',
    `grpcio==${TOOLS}`, `grpcio-tools==${TOOLS}`], {stdio: ['ignore', 'inherit', 'inherit'], timeout: 300000});
  fs.writeFileSync(path.join(next, marker), '');
  fs.rmSync(lib, {recursive: true, force: true});
  fs.renameSync(next, lib); // only a complete install gets the name that takes look for
}

// `grpcurl(user, args)` and `shell(user, command)`, which runs in `dir`, the client's folder.
export const clients = ({tokens, dir, lib}) => ({
  grpcurl: (user, args) => run('docker', ['run', '--rm', '--network', 'host', '--memory', '200m', '--user', ME, '-e', 'WEST', '-v', `${dir}:/w`, '-w', '/w',
    GRPCURL, '-plaintext', '-expand-headers', '-H', 'authorization: Bearer ${WEST}', ...args], {env: {WEST: tokens[user]}}),
  shell: (user, command) => run('docker', [...python(dir, lib, ['-e', 'WEST']), 'sh', '-c', command], {env: {WEST: tokens[user]}}),
});
