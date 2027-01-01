// A real Prometheus for one take: the pinned image, on 127.0.0.1 only, with
// its own prometheus.yml. The scrape secret reaches it as a file only this
// user can read, so the container runs as this user.
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';

const IMAGE = 'prom/prometheus:v3.5.0';

const config = (port, host) => `global:
  scrape_interval: 5s
  scrape_timeout: 5s
scrape_configs:
  - job_name: shop
    metrics_path: /metrics
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/scrape.secret
    static_configs:
      - targets: ["127.0.0.1:${host}"]
  - job_name: prometheus
    static_configs:
      - targets: ["127.0.0.1:${port}"]
`;
export async function startPrometheus(stage, {dir, port, host, secret}) {
  fs.mkdirSync(dir, {recursive: true});
  const put = (name, text, mode) => { fs.rmSync(path.join(dir, name), {force: true}); fs.writeFileSync(path.join(dir, name), text, {mode}); };
  put('prometheus.yml', config(port, host), 0o644);
  put('scrape.secret', secret, 0o600);
  const pull = spawnSync('docker', ['pull', '-q', IMAGE], {encoding: 'utf8', timeout: 300000});
  if (pull.status !== 0) throw new Error(`docker pull ${IMAGE}: ${pull.stderr}`);

  const url = `http://127.0.0.1:${port}`;
  const query = async (expr) => {
    const r = await (await fetch(`${url}/api/v1/query?query=${encodeURIComponent(expr)}`)).json();
    if (r.status !== 'success') throw new Error(`Prometheus: ${expr}: ${r.error}`);
    return r.data.result.map((s) => ({labels: s.metric, value: s.value[1]}));
  };
  // In the foreground: the stage's SIGTERM reaches the container through the docker client.
  // Ready once it holds half a minute of samples, the flat line the film's graph starts from.
  await stage.spawn('prometheus', 'docker', ['run', '--rm', '--network', 'host', '--memory', '400m',
    '--user', `${process.getuid()}:${process.getgid()}`, '--tmpfs', '/prometheus:mode=1777', '-v', `${dir}:/etc/prometheus:ro`, IMAGE,
    '--config.file=/etc/prometheus/prometheus.yml', `--web.listen-address=127.0.0.1:${port}`, '--storage.tsdb.path=/prometheus'], {timeoutMs: 150000,
    ready: async () => { try { return Number((await query('min(count_over_time(shop_orders[2m]))'))[0]?.value) >= 7; } catch { return false; } }});
  return {url, query};
}
