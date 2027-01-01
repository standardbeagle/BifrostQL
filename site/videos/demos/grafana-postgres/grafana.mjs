// A real Grafana for one take: the pinned image, on 127.0.0.1 only, with a data
// source on SQL Server itself, one PostgreSQL data source per shop login, and a
// dashboard for each kind, all from Grafana's own provisioning files. Passwords reach it through its environment.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';

const IMAGE = 'grafana/grafana:13.4.1';
const TYPE = 'grafana-postgresql-datasource';
const DIRECT = 'mssql';
// The panel both dashboards share, word for word.
const TOTAL_PANEL = 1;
const TOTAL_QUERY = 'SELECT total FROM orders';

const dashboard = (uid, ds, orders, more, templating = []) => {
  const panel = (id, type, title, gridPos, rawSql, extra = {}) => ({id, type, title, gridPos, datasource: ds,
    targets: [{refId: 'A', datasource: ds, rawSql, rawQuery: true, editorMode: 'code', format: 'table'}], ...extra});
  return {
    uid, title: 'Shop sales', schemaVersion: 39, timezone: 'utc', editable: true,
    time: {from: '2026-12-01T00:00:00.000Z', to: '2027-01-01T00:00:00.000Z'},
    templating: {list: templating},
    panels: [
      panel(TOTAL_PANEL, 'stat', 'Sales', {x: 0, y: 0, w: 8, h: 7}, TOTAL_QUERY,
        {fieldConfig: money(), options: {graphMode: 'none', reduceOptions: {calcs: ['sum'], fields: '', values: false}}}),
      panel(2, 'timeseries', 'Orders over time', {x: 8, y: 0, w: 16, h: 7},
        'SELECT placed_at, total FROM orders WHERE $__timeFilter(placed_at)\nORDER BY placed_at',
        {fieldConfig: money({min: 0, custom: {drawStyle: 'bars', barAlignment: 0, barMaxWidth: 34, fillOpacity: 70, lineWidth: 1}}),
          options: {legend: {showLegend: false}}}),
      panel(3, 'table', 'Orders', {x: 0, y: 7, w: more.length ? 15 : 24, h: more.length ? 7 : 9}, orders,
        {fieldConfig: {defaults: {decimals: 2, custom: {align: 'left'}}, overrides: [
          {matcher: {id: 'byName', options: 'customers.name'}, properties: [{id: 'displayName', value: 'customer'}]},
          {matcher: {id: 'byName', options: 'id'}, properties: [{id: 'decimals', value: 0}, {id: 'custom.width', value: 90}]}]},
        options: {cellHeight: 'md'}}),
      ...more.map((m) => panel(...m)),
    ],
  };
};
const money = (extra = {}) => ({defaults: {unit: 'currencyUSD', decimals: 2, color: {mode: 'fixed', fixedColor: 'green'}, ...extra}, overrides: []});
const DASHBOARDS = {
  // Grafana on SQL Server itself: nobody typed the region.
  direct: dashboard('direct', {type: DIRECT, uid: 'shop-direct'},
    'SELECT o.id, c.name AS customer, o.region, o.status, o.total FROM orders o INNER JOIN customers c ON o.customer_id = c.id ORDER BY o.id', []),
  // The same through BifrostQL's Postgres port; the drop-down picks the login.
  shop: dashboard('shop', {type: TYPE, uid: '${ds}'},
    'SELECT o.id, c.name, o.region, o.status, o.total FROM orders o INNER JOIN customers c ON o.customer_id = c.id ORDER BY o.id',
    [[4, 'barchart', 'Sales by status', {x: 15, y: 7, w: 9, h: 7}, 'SELECT status, sales FROM sales_by_status ORDER BY status',
      {fieldConfig: money({min: 0}), options: {legend: {showLegend: false}, showValue: 'always'}}]],
    [{name: 'ds', label: 'Data source', type: 'datasource', query: TYPE, current: {text: 'shop-west', value: 'shop-west'}}]),
};

export async function startGrafana(stage, {dir, port, pg, secrets, db}) {
  const prov = path.join(dir, 'provisioning');
  const put = (rel, text) => {
    const f = path.join(prov, rel);
    fs.mkdirSync(path.dirname(f), {recursive: true});
    fs.writeFileSync(f, text);
  };
  const logins = Object.keys(secrets);
  put('datasources/shop.yaml', `apiVersion: 1\ndatasources:\n${logins.map((l) => `  - name: shop-${l}
    uid: shop-${l}
    type: ${TYPE}
    access: proxy
    url: 127.0.0.1:${pg}
    user: ${l}
    editable: true
    jsonData: {database: shop, sslmode: require, postgresVersion: 1600}
    secureJsonData: {password: $${l.toUpperCase()}_PW}
`).join('')}  - name: shop-direct
    uid: shop-direct
    type: ${DIRECT}
    access: proxy
    url: ${db.server}
    user: ${db.user}
    jsonData: {database: ${db.name}, encrypt: 'false'}
    secureJsonData: {password: $DIRECT_PW}
`);
  put('dashboards/shop.yaml', 'apiVersion: 1\nproviders:\n  - name: shop\n    type: file\n    options: {path: /etc/grafana/provisioning/dashboards/json}\n');
  for (const [name, json] of Object.entries(DASHBOARDS)) put(`dashboards/json/${name}.json`, JSON.stringify(json));

  const url = `http://127.0.0.1:${port}`;
  const pull = spawnSync('docker', ['pull', '-q', IMAGE], {encoding: 'utf8', timeout: 300000});
  if (pull.status !== 0) throw new Error(`docker pull ${IMAGE}: ${pull.stderr}`);
  const settings = {
    GF_SERVER_HTTP_ADDR: '127.0.0.1', GF_SERVER_HTTP_PORT: String(port), GF_GRPC_SERVER_ADDRESS: '127.0.0.1:0',
    GF_SECURITY_ALLOW_EMBEDDING: 'true', // the film's frame page holds it in an iframe
    GF_AUTH_ANONYMOUS_ENABLED: 'true', GF_AUTH_ANONYMOUS_ORG_ROLE: 'Admin', // no sign-in page on camera; loopback only
    GF_ANALYTICS_REPORTING_ENABLED: 'false', GF_ANALYTICS_CHECK_FOR_UPDATES: 'false', GF_NEWS_NEWS_FEED_ENABLED: 'false',
  };
  const env = {GF_SECURITY_ADMIN_PASSWORD: crypto.randomBytes(18).toString('base64url'), DIRECT_PW: db.password,
    ...Object.fromEntries(logins.map((l) => [`${l.toUpperCase()}_PW`, secrets[l]]))};
  // In the foreground: the stage's SIGTERM reaches the container through the docker client.
  await stage.spawn('grafana', 'docker', ['run', '--rm', '--network', 'host', '--memory', '1g',
    ...Object.entries(settings).flatMap(([k, v]) => ['-e', `${k}=${v}`]), ...Object.keys(env).flatMap((k) => ['-e', k]),
    '-v', `${prov}:/etc/grafana/provisioning:ro`, IMAGE], {env, timeoutMs: 180000,
    ready: async () => {
      for (const p of ['/api/health', `/api/plugins/${TYPE}/settings`, `/api/plugins/${DIRECT}/settings`, '/api/dashboards/uid/shop', '/api/dashboards/uid/direct']) {
        try { if (!(await fetch(url + p)).ok) return false; } catch { return false; }
      }
      return true;
    }});
  return {
    direct: `${url}/d/direct/shop-sales?kiosk=true`,
    directEditor: `${url}/d/direct/shop-sales?editPanel=${TOTAL_PANEL}&kiosk`,
    dashboard: `${url}/d/shop/shop-sales?kiosk=true&var-ds=shop-west`,
    east: `${url}/d/shop/shop-sales?kiosk=true&var-ds=shop-east`,
    dataSource: `${url}/connections/datasources/edit/shop-west?kiosk`,
    editor: `${url}/d/shop/shop-sales?var-ds=shop-west&editPanel=${TOTAL_PANEL}&kiosk`,
  };
}
