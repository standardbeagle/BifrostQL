import { useEffect, useMemo, useState } from 'react';
import {
  buildDeleteMutation,
  buildUpdateMutation,
  useBifrostMutation,
  useBifrostTable,
  useDbSchema,
} from '@bifrostql/react';

const TABLE = 'tblStock';

// Column headings and edit rights come from the server's schema: a metadata
// `label` renames a column, a write-deny policy locks it. No API code here.
export function InventoryScreen() {
  const schema = useDbSchema();
  const stock = schema.findTable(TABLE);
  const [whse, setWhse] = useState('CLE');
  const [edit, setEdit] = useState<{ id: string; field: string; value: string } | null>(null);
  // A click on a cell the schema marks read-only for this caller says so.
  const [denied, setDenied] = useState<{ id: string; field: string } | null>(null);
  useEffect(() => {
    if (!denied) return;
    const t = setTimeout(() => setDenied(null), 4000);
    return () => clearTimeout(t);
  }, [denied]);

  const columns = useMemo(
    () =>
      (stock?.columns ?? [])
        .filter((c) => c.dbName !== 'DeletedDt')
        .map((c) => ({
          field: c.graphQlName,
          header: c.metadata?.find((m) => m.key === 'label')?.value ?? c.dbName,
          editable: c.writable && !c.isPrimaryKey,
          numeric: /int|money|decimal/.test(c.dbType),
        })),
    [stock],
  );

  // Rows, paging and sort. The row key is the table's primary key as the
  // schema publishes it: here a composite (whseCode, itemNo).
  const table = useBifrostTable({
    table: TABLE,
    columns,
    filter: { whseCode: { _eq: whse } },
    defaultSort: [{ field: 'itemNo', direction: 'asc' }],
    pagination: { pageSize: 11 },
    enabled: !!stock,
  });

  // Every write carries an Idempotency-Key header, so a retried save is one intent.
  const save = useBifrostMutation(buildUpdateMutation(TABLE), { invalidateQueries: [TABLE] });
  const remove = useBifrostMutation(buildDeleteMutation(TABLE), { invalidateQueries: [TABLE] });
  const keyOf = (row: Record<string, unknown>) =>
    Object.fromEntries(([] as string[]).concat(table.rowKey).map((k) => [k, row[k]]));

  const commit = (row: Record<string, unknown>) => {
    if (!edit) return;
    const col = columns.find((c) => c.field === edit.field)!;
    const value = col.numeric ? Number(edit.value) : edit.value;
    save.mutate({ detail: { ...keyOf(row), [edit.field]: value } }, { onSettled: () => setEdit(null) });
  };

  return (
    <section className="screen">
      <div className="toolbar">
        <h1>Stock on hand</h1>
        <div className="seg" role="group" aria-label="Warehouse">
          {['CLE', 'DAY', 'FWA'].map((w) => (
            <button key={w} className={w === whse ? 'on' : ''} onClick={() => setWhse(w)}>
              {w}
            </button>
          ))}
        </div>
        <span className="count" data-testid="row-count">{table.totalRows ?? '…'} rows</span>
      </div>
      <table className="grid">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c.field} data-field={c.field} className={c.numeric ? 'num' : ''}>
                {c.header}
                {!c.editable && !table.rowKey.includes(c.field) && <span className="lock" title="read-only"> 🔒</span>}
              </th>
            ))}
            <th className="act" />
          </tr>
        </thead>
        <tbody>
          {table.data.map((row: Record<string, unknown>) => {
            const id = table.rowId(row);
            return (
              <tr key={id} data-row={String(row.itemNo)}>
                {columns.map((c) => {
                  const editing = edit?.id === id && edit.field === c.field;
                  return (
                    <td
                      key={c.field}
                      data-field={c.field}
                      className={(c.numeric ? 'num ' : '') + (c.editable ? 'editable' : '')}
                      onClick={() => {
                        if (c.editable) { if (!editing) setEdit({ id, field: c.field, value: String(row[c.field] ?? '') }); }
                        else if (!table.rowKey.includes(c.field)) setDenied({ id, field: c.field });
                      }}
                    >
                      {editing ? (
                        <input
                          autoFocus
                          value={edit.value}
                          onChange={(e) => setEdit({ ...edit, value: e.target.value })}
                          onKeyDown={(e) => e.key === 'Enter' && commit(row)}
                        />
                      ) : (
                        <>
                          {denied?.id === id && denied.field === c.field && (
                            <span className="ro" role="status">🔒 read-only for your role</span>
                          )}
                          {fmt(row[c.field])}
                        </>
                      )}
                    </td>
                  );
                })}
                <td className="act">
                  <button aria-label={`Remove ${row.itemNo}`} onClick={() => remove.mutate({ detail: keyOf(row) })}>
                    Remove
                  </button>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
      {save.error && <p className="err">{save.error.message}</p>}
    </section>
  );
}

function fmt(v: unknown) {
  if (v == null) return '';
  if (typeof v === 'string' && /^\d{4}-\d\d-\d\dT/.test(v)) return v.slice(0, 10);
  return String(v);
}
