import { test, expect } from '@playwright/test';
import { execFileSync, spawn } from 'child_process';
import { listGroupMembers, stopProcessGroup } from '../server-process';

/**
 * Pins the property that actually broke: the E2E server is a CHILD of the
 * `dotnet run` launcher, so signalling the recorded PID does not reliably stop
 * it — a run whose launcher dies without forwarding the signal leaves the real
 * server holding its port forever. These tests use a cheap launcher/child stand-in
 * (`sh` + `sleep`) so they prove the lifecycle logic without a server build.
 */

/** Launcher process that owns a long-lived child, in its own process group. */
function spawnLauncherWithChild() {
  const proc = spawn('sh', ['-c', 'sleep 600 & wait'], {
    stdio: 'ignore',
    detached: true,
  });
  return proc.pid!;
}

async function settle(ms = 500) {
  await new Promise(resolve => setTimeout(resolve, ms));
}

test.describe('E2E server process-group teardown', () => {
  test('killing only the launcher PID strands the child (the leak this fixes)', async () => {
    const group = spawnLauncherWithChild();
    await settle();
    expect(listGroupMembers(group).length).toBeGreaterThanOrEqual(2);

    process.kill(group, 'SIGKILL'); // launcher only — no chance to forward
    await settle(1000);

    const survivors = listGroupMembers(group);
    expect(survivors.length, 'child survives a launcher-only kill').toBeGreaterThan(0);

    // Clean up via the group so the test itself leaks nothing.
    await stopProcessGroup(group, 'stranded child');
    expect(listGroupMembers(group)).toHaveLength(0);
  });

  test('stopProcessGroup reaps launcher and child, and verifies death', async () => {
    const group = spawnLauncherWithChild();
    await settle();
    expect(listGroupMembers(group).length).toBeGreaterThanOrEqual(2);

    const leaked = await stopProcessGroup(group, 'test server');

    expect(leaked, 'nothing survives teardown').toHaveLength(0);
    expect(listGroupMembers(group)).toHaveLength(0);
  });

  test('stopProcessGroup escalates to SIGKILL when SIGTERM is ignored', async () => {
    const proc = spawn('sh', ['-c', 'trap "" TERM; sleep 600 & wait'], {
      stdio: 'ignore',
      detached: true,
    });
    const group = proc.pid!;
    await settle();
    expect(listGroupMembers(group).length).toBeGreaterThanOrEqual(1);

    const leaked = await stopProcessGroup(group, 'SIGTERM-ignoring server', 1_000, 5_000);

    expect(leaked).toHaveLength(0);
    expect(listGroupMembers(group)).toHaveLength(0);
  });

  test('sees the group on a host whose full process listing passes 1 MiB', async () => {
    // A shared runner's `ps -eo pid=,pgid=,args=` printed 3.5 MB, past
    // execFileSync's 1 MiB default buffer; the ENOBUFS was read as "group gone",
    // so the three facts above failed with "Received: 0" and global teardown
    // leaked live servers. Crowd this host the same way: 10 processes with 120 KB
    // command lines (one argument stays under Linux's 128 KiB MAX_ARG_STRLEN).
    const pad = 'x'.repeat(120_000);
    const crowders = Array.from({ length: 10 }, () =>
      spawn('sh', ['-c', 'sleep 600', 'crowder', pad], { stdio: 'ignore', detached: true }).pid!);
    const group = spawnLauncherWithChild();
    try {
      await settle();
      // Control: the listing really is past the old buffer, so this host now
      // reproduces the runner's failure.
      const listing = execFileSync('ps', ['-eo', 'pid=,pgid=,args='], { maxBuffer: 64 * 1024 * 1024 });
      expect(listing.length).toBeGreaterThan(1024 * 1024);

      expect(listGroupMembers(group).length).toBeGreaterThanOrEqual(2);
      expect(await stopProcessGroup(group, 'test server')).toHaveLength(0);
      expect(listGroupMembers(group)).toHaveLength(0);
    } finally {
      for (const pid of crowders) await stopProcessGroup(pid, 'crowder');
      await stopProcessGroup(group, 'test server');
    }
  });

  test('stopProcessGroup on a dead group is a no-op', async () => {
    const group = spawnLauncherWithChild();
    await settle();
    await stopProcessGroup(group, 'test server');

    await expect(stopProcessGroup(group, 'already-dead server')).resolves.toHaveLength(0);
  });
});
