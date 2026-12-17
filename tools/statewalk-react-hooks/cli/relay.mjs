#!/usr/bin/env node
// statewalk's driver command for a hook model run from Vitest: joins the Vitest worker's Unix socket
// and passes the JSON-lines protocol through, stdin to the socket and the socket to stdout.
//   node relay.mjs <socket>
import { createConnection } from 'node:net';

const socket = createConnection(process.argv[2]);
socket.on('error', (e) => {
  process.stderr.write(`statewalk react-hooks relay: ${e.message}\n`);
  process.exit(3);
});
process.stdin.pipe(socket);
socket.pipe(process.stdout);
socket.on('close', () => process.exit(0));
