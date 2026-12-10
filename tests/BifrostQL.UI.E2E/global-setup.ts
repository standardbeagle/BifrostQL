import { spawn, spawnSync, ChildProcess } from 'child_process';
import * as fs from 'fs';
import * as path from 'path';
import * as net from 'net';
import * as os from 'os';
import { reapStaleServer, stopProcessGroup } from './server-process';

const SERVER_URL_FILE = path.join(__dirname, '.server-url');
const PID_FILE = path.join(__dirname, '.server-pid');
const CONFIG_DIR_FILE = path.join(__dirname, '.server-config-dir');
// bifrostui itself, run through the suite's host project: the product's command line and web
// host with a scripted chat model registered (tests/BifrostQL.UI.E2E.Host), so the Assistant
// pane is driven with no network and no api key. The scripted model lives only in that test
// project; the shipped bifrostui has no switch that selects it.
const PROJECT_PATH = path.join(__dirname, '../BifrostQL.UI.E2E.Host/BifrostQL.UI.E2E.Host.csproj');
// Headless server readiness budget. The server itself binds in a few seconds
// once built (see the explicit build step below), so this only needs to cover
// runtime startup — not a cold compile.
const STARTUP_TIMEOUT = 120_000;
// A cold build of the UI host and its project references takes a few minutes on
// a loaded runner; one that is still going after this has hung.
const BUILD_TIMEOUT = 15 * 60_000;

async function findFreePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.listen(0, () => {
      const port = (server.address() as net.AddressInfo).port;
      server.close(() => resolve(port));
    });
    server.on('error', reject);
  });
}

async function waitForServer(url: string, timeoutMs: number): Promise<void> {
  const start = Date.now();
  while (Date.now() - start < timeoutMs) {
    try {
      const response = await fetch(`${url}/api/health`);
      if (response.ok) return;
    } catch {
      // server not ready yet
    }
    await new Promise(r => setTimeout(r, 500));
  }
  throw new Error(`Server at ${url} did not start within ${timeoutMs}ms`);
}

/**
 * Safety net for the run BEFORE this one: if its teardown never executed (runner
 * crashed or was killed) the marker files survive pointing at a live server.
 * Overwriting them blindly — as this used to — orphans that server permanently,
 * with nothing left able to identify it. Reconcile instead: kill it if alive,
 * drop the markers either way.
 */
async function reconcileMarkers() {
  if (fs.existsSync(PID_FILE)) {
    const pid = parseInt(fs.readFileSync(PID_FILE, 'utf-8').trim(), 10);
    if (Number.isInteger(pid) && pid > 0) {
      await reapStaleServer(pid);
    }
    fs.rmSync(PID_FILE, { force: true });
  }
  fs.rmSync(SERVER_URL_FILE, { force: true });
}

export default async function globalSetup() {
  await reconcileMarkers();

  // Build explicitly first. `dotnet run` would otherwise fold a cold compile
  // (~20s+) into the server-readiness window, which is what made startup flaky
  // under the old 60s cap in clean/CI environments. With the build done, the
  // spawned `dotnet run --no-build` only needs to boot the runtime.
  console.log('Building BifrostQL.UI...');
  // spawnSync blocks the event loop, so the config's globalTimeout cannot fire
  // while it waits: a build that hangs (a stuck restore, a locked file) would
  // hold the run forever. It gets its own bound.
  const build = spawnSync('dotnet', ['build', PROJECT_PATH, '-c', 'Debug', '--nologo', '-v', 'quiet'], {
    stdio: 'inherit',
    timeout: BUILD_TIMEOUT,
    killSignal: 'SIGKILL',
  });
  if (build.error || build.status !== 0) {
    throw new Error(build.error
      ? `dotnet build did not finish within ${BUILD_TIMEOUT / 60_000} min: ${build.error.message}`
      : `dotnet build failed with exit code ${build.status}`);
  }

  const port = await findFreePort();
  const baseUrl = `http://localhost:${port}`;

  // The server keeps its vault and saved objects (reports, charts, queries)
  // beside the vault file, by default in the user's own config directory. The
  // suite gets a fresh one per run, so a run never meets the objects an earlier
  // run saved (a saved name is now unique: a second "Product list" asks to
  // replace the first) and never writes into a developer's real config.
  const configDir = fs.mkdtempSync(path.join(os.tmpdir(), 'bifrost-e2e-'));
  fs.writeFileSync(CONFIG_DIR_FILE, configDir);

  console.log(`Starting BifrostQL server on port ${port}...`);

  const serverProcess: ChildProcess = spawn('dotnet', [
    'run', '--no-build', '--project', PROJECT_PATH, '--',
    '--headless', '--port', port.toString(),
    // The SQL console, visual query builder and form builder are gated on the
    // Photino bridge, which does not exist headless. This exposes the same
    // handlers over loopback HTTP so those panes are reachable here. It is a
    // test-only flag — the bridge runs arbitrary SQL with no authentication of
    // its own — and the server it enables is bound to loopback and torn down
    // with the suite.
    '--enable-http-bridge',
    '--vault', path.join(configDir, 'vault.json'),
  ], {
    stdio: ['ignore', 'pipe', 'pipe'],
    // `dotnet run` execs the application as a CHILD, so serverProcess.pid is the
    // launcher's. Detaching makes the launcher a process-group leader that the
    // application inherits, so teardown can signal the GROUP and actually reach
    // the server. Without this the recorded PID cannot stop the real listener.
    detached: true,
  });

  // Log server output for debugging
  serverProcess.stdout?.on('data', (data: Buffer) => {
    const line = data.toString().trim();
    if (line) console.log(`[server] ${line}`);
  });

  serverProcess.stderr?.on('data', (data: Buffer) => {
    const line = data.toString().trim();
    if (line) console.error(`[server:err] ${line}`);
  });

  serverProcess.on('error', (err) => {
    console.error(`Failed to start server: ${err.message}`);
  });

  // The recorded PID doubles as the process-group id thanks to `detached: true`.
  const serverGroup = serverProcess.pid!;

  // Write PID and URL for teardown and config
  fs.writeFileSync(PID_FILE, serverGroup.toString());
  fs.writeFileSync(SERVER_URL_FILE, baseUrl);

  try {
    await waitForServer(baseUrl, STARTUP_TIMEOUT);
    console.log(`BifrostQL server ready at ${baseUrl}`);
  } catch (err) {
    // Same group-signalling escalation as teardown — a server that failed its
    // readiness check may still have bound the port.
    await stopProcessGroup(serverGroup, 'BifrostQL server (failed startup)');
    fs.rmSync(PID_FILE, { force: true });
    fs.rmSync(SERVER_URL_FILE, { force: true });
    throw err;
  }
}
