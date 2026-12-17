/**
 * Runs a hook model from a Vitest test file.
 *
 *   hookModel(spec, { model: 'models/use-search.kdl' })
 *
 * registers one Vitest test that runs `statewalk check`, `gen` and `run` on the model, with this test's
 * worker as the driver: statewalk starts cli/relay.mjs as its driver command, the relay joins this
 * worker over a Unix socket, and the session renders the hook here, in Vitest's environment, with the
 * project's own transforms and aliases. The test fails with statewalk's findings: each failing
 * scenario's expected and observed values and the shortest path that reproduces it.
 *
 * When STATEWALK_DRIVER_SOCKET is set (cli/statewalk-react-driver.mjs started this file for a
 * statewalk run that testwalk owns), the test serves that socket instead and statewalk judges.
 */
import { test } from 'vitest';
import { spawn } from 'node:child_process';
import { createServer, createConnection, type Socket } from 'node:net';
import { createInterface } from 'node:readline';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { HookSession, type HookDriverSpec, type ProtocolRequest } from './driver.ts';

export interface HookModelOptions {
  /** The model file, relative to the working directory or absolute. */
  model: string;
  /** Feature files or directories to run. Default: what `statewalk gen` writes for the model. */
  features?: string | string[];
  /** Run the generated refusal scenarios and pass --refusals to `statewalk run`. Off by default: a hook
   *  model's forbidden attempts are mostly its own bounds, which the hook has no reason to refuse. */
  refusals?: boolean;
  /** The statewalk command. Default $STATEWALK, else `statewalk` on PATH. */
  statewalk?: string;
  /** The Vitest test's name. Default `statewalk <model file>`. */
  name?: string;
  /** Per-request driver deadline in seconds. Default 60. */
  deadline?: number;
  /** Judge the run yourself (a sample that expects a failure). Default: the run must pass. */
  verify?: (result: StatewalkRun) => void;
  /** Vitest test timeout in ms. Default 120000. */
  timeout?: number;
}

/** statewalk's `run --json` object (statewalk.run/1), the parts the kit reads. */
export interface StatewalkRun {
  ok: boolean;
  exitCode: number;
  summary: { scenarios: number; passed: number; failed: number; errors: number; notChecked: number };
  scenarios: Array<{
    name: string;
    outcome: 'pass' | 'fail' | 'error' | 'not_checked';
    failure: null | {
      kind: string;
      message: string;
      at: string | null;
      mismatches?: Array<{ instance: string; expected: string; observed: string }>;
      path?: string[];
      shortestPath?: string[];
      reproduced?: string | null;
    };
  }>;
  coverage?: unknown;
  /** Wall time of the whole check+gen+run, in ms. Added by the kit. */
  wallMs?: number;
}

// Path joins, not new URL(): under jsdom the global URL is jsdom's, which Node's fileURLToPath refuses.
const RELAY = join(dirname(fileURLToPath(import.meta.url)), '..', 'cli', 'relay.mjs');

/** Answers protocol lines on a socket until bye or close. */
export function serveSocket(socket: Socket, session: HookSession): Promise<void> {
  return new Promise((done) => {
    const lines = createInterface({ input: socket });
    let chain = Promise.resolve();
    lines.on('line', (line) => {
      if (!line.trim()) return;
      chain = chain.then(async () => {
        const req = JSON.parse(line) as ProtocolRequest;
        const reply = await session.handle(req);
        socket.write(JSON.stringify({ id: req.id, ...reply }) + '\n');
        if (req.op === 'bye') socket.end();
      });
    });
    socket.on('close', () => {
      chain.then(() => session.close()).then(done, done);
    });
  });
}

function sh(cmd: string, args: string[]): Promise<{ code: number; stdout: string; stderr: string }> {
  return new Promise((ok, fail) => {
    const quoted = args.map((a) => `'${a.replace(/'/g, `'\\''`)}'`).join(' ');
    const child = spawn(`${cmd} ${quoted}`, { shell: true, stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '';
    let stderr = '';
    child.stdout.on('data', (d) => (stdout += d));
    child.stderr.on('data', (d) => (stderr += d));
    child.on('error', fail);
    child.on('close', (code) => ok({ code: code ?? -1, stdout, stderr }));
  });
}

function parse(label: string, r: { code: number; stdout: string; stderr: string }): any {
  try {
    return JSON.parse(r.stdout.slice(r.stdout.indexOf('{')));
  } catch {
    throw new Error(`statewalk ${label} exited ${r.code} with no JSON:\n${r.stdout}\n${r.stderr}`);
  }
}

/** Runs check, gen (unless features are given) and run with this process as the driver. */
export async function runHookModel(spec: HookDriverSpec, opts: HookModelOptions): Promise<StatewalkRun> {
  const started = Date.now();
  const statewalk = opts.statewalk ?? process.env.STATEWALK ?? 'statewalk';
  const model = resolve(opts.model);
  const work = mkdtempSync(join(tmpdir(), 'swrh-'));
  try {
    const check = parse('check', await sh(statewalk, ['check', model, '--out', join(work, 'check'), '--json']));
    if (!check.ok) {
      throw new Error(`statewalk check ${basename(model)} failed:\n${JSON.stringify(check.violations ?? check.problems ?? check, null, 2)}`);
    }
    let features = opts.features ? [opts.features].flat().map((f) => resolve(f)) : undefined;
    if (!features) {
      const out = join(work, 'features');
      const gen = parse('gen', await sh(statewalk, ['gen', model, '--out', out, '--json']));
      if (!gen.ok) throw new Error(`statewalk gen failed: ${JSON.stringify(gen)}`);
      // A hook model's forbidden attempts are mostly its own bounds (a third rerender), not rules the
      // hook enforces, so refusal scenarios run only when asked for.
      features = (gen.files as Array<{ path: string }>)
        .map((f) => resolve(f.path))
        .filter((f) => opts.refusals || basename(f) !== 'refusals.feature');
    }
    const sock = join(work, 'driver.sock');
    const session = new HookSession(spec);
    const served: Promise<void>[] = [];
    const server = createServer((s) => served.push(serveSocket(s, session)));
    await new Promise<void>((ok) => server.listen(sock, ok));
    try {
      const args = ['run', model, ...features, '--driver', `node '${RELAY}' '${sock}'`, '--json', '--deadline', String(opts.deadline ?? 60)];
      if (opts.refusals) args.push('--refusals');
      const r = await sh(statewalk, args);
      await Promise.all(served);
      const run = parse('run', r) as StatewalkRun & { schema?: string; message?: string };
      if (run.schema === 'statewalk.error/1') throw new Error(`statewalk run: ${run.message}\n${JSON.stringify(run)}`);
      run.wallMs = Date.now() - started;
      return run;
    } finally {
      server.close();
      await session.close();
    }
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
}

/** A readable account of every failing scenario. */
export function describeFailures(run: StatewalkRun): string {
  const lines: string[] = [];
  const s = run.summary;
  lines.push(`statewalk: ${s.passed} passed, ${s.failed} failed, ${s.errors} errors, ${s.notChecked} not checked of ${s.scenarios}`);
  for (const sc of run.scenarios) {
    if (sc.outcome !== 'fail' && sc.outcome !== 'error') continue;
    const f = sc.failure!;
    lines.push('', `${sc.outcome.toUpperCase()} ${sc.name}`, `  ${f.kind} at ${f.at ?? '(reset)'}: ${f.message.split('\n')[0]}`);
    for (const m of f.mismatches ?? []) lines.push(`    ${m.instance}: expected ${m.expected}, observed ${m.observed}`);
    if (f.shortestPath?.length) lines.push(`  shortest path: ${f.shortestPath.join(' -> ')}`);
    if (f.reproduced) lines.push(`  ${f.reproduced}`);
  }
  return lines.join('\n');
}

/** Throws with the failures unless the run passed. */
export function assertModelPasses(run: StatewalkRun): void {
  if (!run.ok) throw new Error(describeFailures(run));
}

let claimed = false;

/** The socket to serve, when this hookModel is the one the driver CLI started this file for: the model
 *  and test name match the CLI's --model and --test (when given), and no earlier hookModel claimed it. */
function driverMode(model: string, name: string): string | undefined {
  const sock = process.env.STATEWALK_DRIVER_SOCKET;
  if (!sock || claimed) return undefined;
  const want = process.env.STATEWALK_DRIVER_MODEL;
  if (want && basename(want) !== basename(model)) return undefined;
  const test = process.env.STATEWALK_DRIVER_TEST;
  if (test && test !== name) return undefined;
  claimed = true;
  return sock;
}

/** Registers a Vitest test that checks the hook against its model. */
export function hookModel(spec: HookDriverSpec, opts: HookModelOptions): void {
  const name = opts.name ?? `statewalk ${basename(opts.model)}`;
  const sock = driverMode(opts.model, name);
  if (sock) {
    test(name, async () => {
      const socket = createConnection(sock);
      await serveSocket(socket, new HookSession(spec));
    }, 0);
    return;
  }
  if (process.env.STATEWALK_DRIVER_SOCKET) {
    test.skip(name, () => {});
    return;
  }
  test(name, async () => {
    const run = await runHookModel(spec, opts);
    (opts.verify ?? assertModelPasses)(run);
  }, opts.timeout ?? 120_000);
}
