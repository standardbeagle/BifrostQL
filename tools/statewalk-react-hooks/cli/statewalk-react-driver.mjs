#!/usr/bin/env node
// A statewalk driver command that runs a hook model's Vitest file as the driver, so statewalk (or
// testwalk's models tier) owns the run and reports each scenario:
//
//   statewalk run models/use-search.kdl out/features \
//     --driver "node <kit>/cli/statewalk-react-driver.mjs src/use-search.model.test.ts"
//
// It opens a Unix socket, starts Vitest on that one file with STATEWALK_DRIVER_SOCKET set (the file's
// hookModel then serves the socket instead of running statewalk itself), and relays the protocol
// between its own stdin/stdout and the socket. Vitest's own output goes to stderr, never stdout.
//
// Options: --model <file.kdl> and --test <test name> pick one hookModel when the file declares several
// (default: the first); --config <vitest config>; --project <name>.
import { createServer } from 'node:net';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';

const argv = process.argv.slice(2);
const opt = (name) => {
  const i = argv.indexOf(name);
  if (i < 0) return undefined;
  const v = argv[i + 1];
  argv.splice(i, 2);
  return v;
};
const model = opt('--model');
const testName = opt('--test');
const config = opt('--config');
const project = opt('--project');
const file = argv[0];
if (!file) {
  process.stderr.write('usage: statewalk-react-driver <model test file> [--model m.kdl] [--test name] [--config f] [--project p]\n');
  process.exit(2);
}

const dir = mkdtempSync(join(tmpdir(), 'swrd-'));
const sock = join(dir, 'driver.sock');
const cleanup = () => rmSync(dir, { recursive: true, force: true });

const server = createServer((conn) => {
  process.stdin.pipe(conn);
  conn.pipe(process.stdout);
  conn.on('close', () => server.close());
});
await new Promise((ok) => server.listen(sock, ok));

process.env.STATEWALK_DRIVER_SOCKET = sock;
if (model) process.env.STATEWALK_DRIVER_MODEL = model;
if (testName) process.env.STATEWALK_DRIVER_TEST = testName;

// Vitest is the consumer's: resolve it from the working directory, not from this file.
const require = createRequire(join(process.cwd(), 'package.json'));
const { startVitest } = await import(pathToFileURL(require.resolve('vitest/node')).href);
const quiet = { onInit() {} };
let vitest;
try {
  vitest = await startVitest(
    'test',
    [resolve(file)],
    { watch: false, run: true, reporters: [quiet], config, project, passWithNoTests: false },
    {},
    { stdout: process.stderr, stderr: process.stderr },
  );
} catch (e) {
  process.stderr.write(`statewalk-react-driver: vitest did not start: ${e?.stack ?? e}\n`);
  cleanup();
  process.exit(3);
}
await vitest?.close();
server.close();
cleanup();
const failed = vitest?.state.getCountOfFailedTests?.() ?? 0;
process.exit(failed ? 3 : 0);
