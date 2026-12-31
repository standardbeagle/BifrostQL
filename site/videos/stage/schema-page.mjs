// "Here is the database you already have": a page rendered from the database's
// own catalog (tables, columns, types, keys, foreign keys, live row counts), for
// demos that open on an existing schema. Nothing on it is typed by hand.
//
//   const report = sqlServerSchema(db);            // reads INFORMATION_SCHEMA + sys.foreign_keys
//   stage.routes['/schema'] = async () => ({body: schemaPage(report, {title, kicker})});

import {escapeHtml} from './html.mjs';
const esc = escapeHtml;

export function sqlServerSchema(db) {
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));
  const cols = rows(`SELECT c.TABLE_NAME, c.COLUMN_NAME, c.DATA_TYPE,
      COALESCE(CAST(c.CHARACTER_MAXIMUM_LENGTH AS varchar(10)), ''), c.IS_NULLABLE,
      CASE WHEN EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE k
        ON k.CONSTRAINT_NAME = tc.CONSTRAINT_NAME WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY' AND k.TABLE_NAME = c.TABLE_NAME
        AND k.COLUMN_NAME = c.COLUMN_NAME) THEN 'PK' ELSE '' END
    FROM INFORMATION_SCHEMA.COLUMNS c JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_NAME = c.TABLE_NAME AND t.TABLE_TYPE = 'BASE TABLE'
    ORDER BY c.TABLE_NAME, c.ORDINAL_POSITION;`);
  const fks = rows(`SELECT OBJECT_NAME(f.parent_object_id), COL_NAME(fc.parent_object_id, fc.parent_column_id), OBJECT_NAME(f.referenced_object_id)
    FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = f.object_id;`);
  const counts = rows(`SELECT t.name, SUM(p.rows) FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0,1) GROUP BY t.name;`);
  const tables = new Map();
  for (const [t, c, type, len, nullable, pk] of cols) {
    if (!tables.has(t)) tables.set(t, {name: t, columns: [], rows: 0});
    const fk = fks.find(([ft, fc]) => ft === t && fc === c);
    const ty = len ? `${type}(${len === '-1' ? 'max' : len})` : type;
    tables.get(t).columns.push({name: c, type: ty, nullable: nullable === 'YES', pk: pk === 'PK', fk: fk ? fk[2] : null});
  }
  for (const [t, n] of counts) if (tables.has(t)) tables.get(t).rows = Number(n);
  const list = [...tables.values()];
  return {database: db.name, engine: 'SQL Server', tables: list, totalRows: list.reduce((a, t) => a + t.rows, 0),
    foreignKeys: fks.length};
}

// The page. Columns: one card per table, keys marked, row count in the header.
// `columns` cards per row and `zoom` let a small schema fill the frame.
export function schemaPage(report, {title = 'Existing database', kicker = '', order = null, columns = 3, zoom = 1} = {}) {
  const tables = order ? order.map((n) => report.tables.find((t) => t.name === n)).filter(Boolean) : report.tables;
  const card = (t) => `<section class="t" data-table="${esc(t.name)}">
    <header><b>dbo.${esc(t.name)}</b><span>${t.rows.toLocaleString('en-US')} rows</span></header>
    <ul>${t.columns.map((c) => `<li class="${c.pk ? 'pk' : ''}"><i>${c.pk ? 'PK' : c.fk ? 'FK' : ''}</i><code>${esc(c.name)}</code><em>${esc(c.type)}${c.nullable ? '' : ' not null'}</em>${c.fk ? `<u>→ ${esc(c.fk)}</u>` : ''}</li>`).join('')}</ul>
  </section>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
  body{zoom:${zoom};margin:0;background:#1e1f24;color:#d7dae0;font:13px/1.35 'Segoe UI',Tahoma,system-ui,sans-serif}
  .top{display:flex;align-items:baseline;gap:14px;padding:14px 22px 10px;background:#2b2d33;border-bottom:1px solid #3a3d45}
  .top h1{margin:0;font:600 18px 'Segoe UI',system-ui;color:#fff}.top .k{color:#9aa1ad;font-weight:600}
  .top .db{margin-left:auto;font:12px Consolas,'DejaVu Sans Mono',monospace;color:#8fb6ff}
  .grid{display:grid;grid-template-columns:repeat(${columns},1fr);gap:12px;padding:14px 22px}
  .t{background:#26282e;border:1px solid #3a3d45;border-radius:6px;overflow:hidden}
  .t header{display:flex;justify-content:space-between;padding:7px 10px;background:#30333a;border-bottom:1px solid #3a3d45}
  .t header b{font:600 13px Consolas,'DejaVu Sans Mono',monospace;color:#ffd78a}.t header span{color:#9aa1ad;font-size:12px}
  ul{list-style:none;margin:0;padding:5px 0}li{display:grid;grid-template-columns:24px auto 1fr;gap:6px;padding:2px 10px;align-items:baseline}
  li i{font:700 9px system-ui;color:#e7b54a;font-style:normal}li code{font:12.5px Consolas,'DejaVu Sans Mono',monospace;color:#e6e8ec}
  li em{color:#7f8794;font:11.5px Consolas,monospace;font-style:normal;text-align:right}li u{grid-column:2/4;color:#7aa2e8;font-size:11px;text-decoration:none}
  li.pk code{color:#ffe2a8}
  </style></head><body>
  <div class="top"><h1>${esc(title)}</h1><span class="k">${esc(kicker)}</span>
  <span class="db">${esc(report.engine)} · ${report.tables.length} tables · ${report.foreignKeys} foreign keys · ${report.totalRows.toLocaleString('en-US')} rows</span></div>
  <div class="grid">${tables.map(card).join('')}</div></body></html>`;
}
