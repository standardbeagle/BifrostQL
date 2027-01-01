// The Redis this film ends without: a real Redis container for one take, on
// 127.0.0.1 only, and the copy job that fills it from SQL Server.
import {spawnSync} from 'node:child_process';
import {runClient} from '../../stage/doors.mjs';

const IMAGE = 'redis:7.4.2-alpine';

export async function startRedis(stage, port) {
  const pull = spawnSync('docker', ['pull', '-q', IMAGE], {encoding: 'utf8', timeout: 300000});
  if (pull.status !== 0) throw new Error(`docker pull ${IMAGE}: ${pull.stderr}`);
  const args = ['run', '--rm', '-i', '--network', 'host', IMAGE, 'redis-cli', '--no-raw', '-h', '127.0.0.1', '-p', String(port)];
  const cli = (command, input) => runClient(command, 'docker', [...args, ...(command ? command.split(' ') : [])], {input});
  // In the foreground: the stage's SIGTERM reaches the container through the docker client.
  await stage.spawn('redis', 'docker', ['run', '--rm', '--network', 'host', '--memory', '200m', IMAGE,
    'redis-server', '--bind', '127.0.0.1', '--port', String(port), '--save', ''],
  {timeoutMs: 60000, ready: () => spawnSync('docker', [...args, 'PING'], {encoding: 'utf8'}).stdout?.trim() === 'PONG'});
  return {
    cli,
    // One JSON value per row, under the key and in the shape BifrostQL answers:
    // {products: [{id, json}]}. The printer's command stays the same on both.
    copy(tables) {
      const lines = Object.entries(tables).flatMap(([table, rows]) => rows.map((row) =>
        `SET ${table}:${row.id} ${JSON.stringify(row.json)}`));
      const {out} = cli('', lines.join('\n') + '\n');
      const added = out.split('\n').filter((l) => l === 'OK').length;
      if (added !== lines.length) throw new Error(`the copy job wrote ${added} of ${lines.length} rows: ${out}`);
    },
    // Takes the server away and checks that nothing answers on its port.
    async stop() {
      await stage.stopProc('redis');
      for (let i = 0; ; i++) {
        const r = spawnSync('docker', [...args, 'PING'], {encoding: 'utf8'});
        if (/Connection refused/.test(r.stdout + r.stderr)) return;
        if (i > 10) throw new Error(`Redis still answers on ${port}: ${r.stdout}${r.stderr}`);
        await new Promise((done) => setTimeout(done, 300));
      }
    },
  };
}
