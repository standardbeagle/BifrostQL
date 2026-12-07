import { useMemo } from 'react';
import { useBifrostTable, useDbSchema } from '@bifrostql/react';

const TABLE = 'job';
const SHOWN = ['Customer', 'ScheduledOn', 'Status', 'Total'];

// The jobs board. It never mentions a tenant: the host scopes every row to
// the caller's tenant from the token, so this same component shows each
// company only its own jobs.
export function JobsScreen() {
  const schema = useDbSchema();
  const job = schema.findTable(TABLE);

  const columns = useMemo(
    () =>
      (job?.columns ?? [])
        .filter((c) => SHOWN.includes(c.dbName))
        .map((c) => ({
          field: c.graphQlName,
          header: c.metadata?.find((m) => m.key === 'label')?.value ?? c.dbName,
          numeric: /int|money|decimal/.test(c.dbType),
        })),
    [job],
  );

  const table = useBifrostTable({
    table: TABLE,
    columns,
    defaultSort: [{ field: 'scheduledOn', direction: 'asc' }],
    pagination: { pageSize: 9 },
  });

  if (!job) return <div className="empty">Loading…</div>;
  return (
    <section className="screen">
      <div className="toolbar">
        <h1>Jobs</h1>
        <code className="hook" data-testid="hook">useBifrostTable({'{'} table: '{TABLE}' {'}'}) · no tenant filter in the client</code>
        <span className="count" data-testid="row-count">{table.totalRows ?? '…'} jobs</span>
      </div>
      <table className="grid">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c.field} className={c.numeric ? 'num' : ''}>{c.header}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          {table.data.map((row: Record<string, unknown>) => (
            <tr key={table.rowId(row)} data-customer={String(row.customer)}>
              {columns.map((c) => (
                <td key={c.field} className={c.numeric ? 'num' : ''}>{fmt(row[c.field])}</td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </section>
  );
}

function fmt(v: unknown) {
  if (v == null) return '';
  if (typeof v === 'string' && /^\d{4}-\d\d-\d\dT/.test(v)) return v.slice(0, 10);
  return String(v);
}
