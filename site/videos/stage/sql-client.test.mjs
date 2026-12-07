// node --test site/videos/stage/sql-client.test.mjs
// UI-073: runSql piped UTF-8 seed SQL into the mysql client with its latin1
// default, so every non-ASCII value was stored double-encoded ("Søren" as
// "SÃ¸ren"). Each engine's client is now told the input is UTF-8. The
// round-trip facts run against the shared test containers when they are up
// (docker-compose.test.yml) and skip otherwise.
import test from 'node:test';
import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import {ENGINES, runSql, sqlClientArgs} from './stage.mjs';

test('the mysql client reads its input as utf8mb4', () => {
  assert.ok(sqlClientArgs('mysql').includes('--default-character-set=utf8mb4'));
});

test('sqlcmd reads and writes code page 65001 (UTF-8)', () => {
  const args = sqlClientArgs('sqlserver');
  const f = args.indexOf('-f');
  assert.ok(f > 0, 'sqlcmd gets -f');
  assert.equal(args[f + 1], '65001');
});

test('psql is told the client encoding is UTF8', () => {
  const args = sqlClientArgs('postgres');
  const e = args.indexOf('PGCLIENTENCODING=UTF8');
  assert.ok(e > 0 && args[e - 1] === '-e', 'passed to docker exec as an environment variable');
});

const running = (engine) => {
  const r = spawnSync('docker', ['inspect', '-f', '{{.State.Running}}', ENGINES[engine].container], {encoding: 'utf8'});
  return r.status === 0 && r.stdout.trim() === 'true';
};

// The bytes the server stored for a literal sent through runSql: UTF-8 for é is C3A9.
const HEX_OF_E_ACUTE = {
  mysql: "SELECT HEX(CONVERT('é' USING utf8mb4));",
  postgres: "SELECT upper(encode(convert_to('é', 'UTF8'), 'hex'));",
  sqlserver: "SET NOCOUNT ON; SELECT CONVERT(varchar(20), CONVERT(varbinary(20), CAST(N'é' COLLATE Latin1_General_100_CI_AS_SC_UTF8 AS varchar(10))), 2);\nGO\n",
};

for (const engine of ['mysql', 'postgres', 'sqlserver']) {
  test(`${engine}: a non-ASCII literal reaches the server as one character`, {skip: !running(engine) && `${ENGINES[engine].container} is not running`}, () => {
    const out = runSql(engine, HEX_OF_E_ACUTE[engine]).trim().split(/\s+/).pop();
    assert.equal(out, 'C3A9');
  });
}
