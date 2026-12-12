import { useEffect, useId, useState } from 'react';
import { getBuilderSchema, type BuilderSchema } from '../../lib/builder-bridge';
import { useSchemaGeneration } from '../../lib/schema-reload';

export interface PickedTable {
  schema: string;
  table: string;
}

/** The model's tables and columns for the data-tools pickers, loaded on mount and again after each schema reload. */
export function useBuilderSchema(): { schema: BuilderSchema | null; error: string | null } {
  const [schema, setSchema] = useState<BuilderSchema | null>(null);
  const [error, setError] = useState<string | null>(null);
  const schemaGeneration = useSchemaGeneration();
  useEffect(() => {
    let live = true;
    getBuilderSchema().then(
      (s) => { if (live) { setSchema(s); setError(null); } },
      (e: unknown) => { if (live) setError(e instanceof Error ? e.message : String(e)); },
    );
    return () => { live = false; };
  }, [schemaGeneration]);
  return { schema, error };
}

/** A table's identity as one option value; schema and name are joined by a NUL, which neither can hold. */
export const tableKey = (t: PickedTable) => `${t.schema}\u0000${t.table}`;

/**
 * A labelled table select over the model's tables. `value` may name a table the list does
 * not hold yet (a focus request that arrived first); it is kept as its own option so the
 * choice is never silently dropped.
 */
export function TablePicker({
  schema,
  value,
  onChange,
  label = 'Table',
}: {
  schema: BuilderSchema | null;
  value: PickedTable | null;
  onChange: (next: PickedTable | null) => void;
  label?: string;
}) {
  const id = useId();
  const tables = schema?.tables.map((t) => ({ schema: t.schema, table: t.name })) ?? [];
  if (value && !tables.some((t) => tableKey(t) === tableKey(value))) tables.unshift(value);
  return (
    <span className="dba-dt-field">
      <label htmlFor={id}>{label}</label>
      <select
        id={id}
        className="dba-dt-input"
        value={value ? tableKey(value) : ''}
        onChange={(e) => {
          const picked = tables.find((t) => tableKey(t) === e.target.value) ?? null;
          onChange(picked);
        }}
      >
        <option value="">Choose a table…</option>
        {tables.map((t) => (
          <option key={tableKey(t)} value={tableKey(t)}>{t.schema}.{t.table}</option>
        ))}
      </select>
    </span>
  );
}
