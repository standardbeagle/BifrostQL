// node --test site/videos/stage/startup-refusal.test.mjs   (Linux; builds one small web host)
import test, {after, before} from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {REPO} from './stage.mjs';

// A new lab host: nothing in it mentions the guard.
const dir = path.join(REPO, 'site/videos/lab/hosts', `GuardProbe${process.pid}`);
const dll = path.join(dir, 'bin/Debug/net10.0/GuardProbe.dll');
const program = `
var app = WebApplication.CreateBuilder(args).Build();
// After an await, as a service that refuses in the host's own start does.
if (args.Contains("refuse")) { await Task.Delay(1); throw new InvalidOperationException("refused setting"); }
app.Urls.Add("http://127.0.0.1:0");
await app.StartAsync();
if (args.Contains("die")) { new Thread(() => throw new InvalidOperationException("died while running")).Start(); await Task.Delay(-1); }
await app.StopAsync();
`;

before(() => {
  fs.mkdirSync(dir, {recursive: true});
  fs.writeFileSync(path.join(dir, 'GuardProbe.csproj'), `<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
</Project>`);
  fs.writeFileSync(path.join(dir, 'Program.cs'), program);
  const r = spawnSync('dotnet', ['build', path.join(dir, 'GuardProbe.csproj'), '-v', 'q', '--nologo'], {encoding: 'utf8'});
  assert.equal(r.status, 0, r.stdout + r.stderr);
});
after(() => fs.rmSync(dir, {recursive: true, force: true}));

// A core limit of 1 byte: the kernel hands an abort to no crash collector.
const run = (...args) => spawnSync('prlimit', ['--core=1:1', 'dotnet', dll, ...args], {encoding: 'utf8', timeout: 30000});

test('a host that refuses to start exits 1 and says why', () => {
  const r = run('refuse');
  assert.deepEqual([r.status, r.signal], [1, null], r.stderr);
  assert.match(r.stderr, /refused setting/);
});

test('a host that dies while it runs still aborts', () => {
  const r = run('die');
  assert.equal(r.signal, 'SIGABRT', `status ${r.status}: ${r.stderr}`);
  assert.match(r.stderr, /died while running/);
});

test('a host that starts and stops exits 0', () => {
  const r = run();
  assert.deepEqual([r.status, r.signal], [0, null], r.stderr);
});
