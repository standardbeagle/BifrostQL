import { useCallback, useEffect, useMemo, useState } from "react";
import {
  FormRunnerHost,
  parseFormDefinition,
  type FieldWidgetHint,
  type GraphQLFetcher,
} from "@standardbeagle/edit-db";
import { loadFormFieldMetadata } from "./form-field-metadata";
import {
  getBuilderSchema,
  isBuilderBridgeAvailable,
  type BuilderSchema,
  type BuilderTable,
} from "../lib/builder-bridge";
import {
  buildFormFromTable,
  toggleField,
  setFieldLabel,
  setFieldControl,
  setFieldReadOnly,
  setTitle,
  setLayoutColumns,
  moveField,
  setSubformMode,
  visibleFields,
  type FormDefinition,
  type FormControlType,
} from "./form-state";
import { parseFormDefinition as parseStoredForm } from "./forms-storage";
import { createSavedObjectsClient, type SavedObject, type SavedObjectsClient } from "@standardbeagle/edit-db";
import { usePanelSize } from "../hooks/usePanelSize";
import { useReportUnsavedWork } from "../lib/unsaved-work";
import { tableLabel } from "@bifrostql/react";
import { useDialogs } from "../lib/dialogs";
import { chooseSaveSlot } from "../lib/saved-names";
import { useSchemaGeneration } from "../lib/schema-reload";
import { useDesignStatus } from "../lib/design-status";

/** A table option: its shared display label, with the schema added only when two tables would read the same. */
function tableOptionLabel(t: BuilderTable, all: readonly BuilderTable[]): string {
  return tableLabel(t, all);
}

/**
 * Saved forms live in the server's saved-object store (type `form`), with
 * saved queries, charts and dashboards: that store follows `bifrostui --vault`
 * and is what the form runner lists. Writing them to this WebView's
 * localStorage left a form invisible to the runner and to any other window,
 * and outside the vault the operator chose.
 */
export const formStore = createSavedObjectsClient();
export const FORM_SAVED_OBJECT_TYPE = "form" as const;

interface StoredForm {
  object: SavedObject;
  definition: FormDefinition;
}

function toStoredForm(object: SavedObject): StoredForm | null {
  const definition = object.type === FORM_SAVED_OBJECT_TYPE ? parseStoredForm(object.definition) : null;
  return definition ? { object, definition } : null;
}

const CONTROL_OPTIONS: { value: FormControlType; label: string }[] = [
  { value: "text", label: "Text" },
  { value: "textarea", label: "Multi-line" },
  { value: "number", label: "Number" },
  { value: "checkbox", label: "Checkbox" },
  { value: "date", label: "Date" },
  { value: "datetime", label: "Date & time" },
  { value: "select", label: "Dropdown" },
];

/**
 * The Access-style form builder pane: pick a table, then design a bound
 * single-record data-entry form over it — toggle fields, rename labels, choose
 * controls, reorder, and set the layout column count, with a live preview.
 * Definitions persist to the saved-object store (see {@link formStore}). Photino-only; in a browser the schema
 * bridge is absent and a notice is shown.
 *
 * The design preview renders controls disabled. "Run form" opens the live
 * record runtime (task 2.2) over the same transport fetcher the editor uses, so
 * a designed or saved form can be exercised against real data without leaving
 * the pane.
 */
export function FormBuilderPane({
  fetcher,
  loadFieldMetadata = loadFormFieldMetadata,
  store = formStore,
}: {
  fetcher?: GraphQLFetcher;
  /** Where saved forms are read and written. */
  store?: SavedObjectsClient;
  /** Field hints from the host's app-metadata overlay; resolves undefined when it serves none. */
  loadFieldMetadata?: (table: string) => Promise<Record<string, FieldWidgetHint> | undefined>;
}) {
  const editorWidth = usePanelSize({ key: "form-editor-width", initial: 560, min: 320, max: 1100, axis: "x" });
  const [schema, setSchema] = useState<BuilderSchema | null>(null);
  const [schemaError, setSchemaError] = useState<string | null>(null);
  const [def, setDef] = useState<FormDefinition | null>(null);
  const [forms, setForms] = useState<StoredForm[]>([]);
  const { confirm, dialogs } = useDialogs();
  const [activeId, setActiveId] = useState<string | null>(null);
  // `error` distinguishes a real failure from a confirmation. A failed save
  // used to be indistinguishable from a successful one, so a form lost to a
  // quota error still read as "Saved".
  // A failure stays through edits; a confirmation is about the design it was made on.
  const [status, setStatus] = useDesignStatus<{ text: string; error?: boolean }>(def, (shown) => shown.error === true);
  // The form currently open in the live runtime overlay, or null when designing.
  const [runningDef, setRunningDef] = useState<FormDefinition | null>(null);
  const [runningMetadata, setRunningMetadata] = useState<Record<string, FieldWidgetHint> | undefined>(undefined);

  // Unsaved: a design not yet saved, or one that differs from its saved copy.
  const savedDef = activeId === null ? null : forms.find((f) => f.object.id === activeId)?.definition ?? null;
  const formDirty = def !== null && (savedDef === null || (def !== savedDef && JSON.stringify(def) !== JSON.stringify(savedDef)));
  useReportUnsavedWork("form builder design", formDirty);
  // Values typed into the running form: the shell asks before leaving the editor.
  const [entryDirty, setEntryDirty] = useState(false);
  useReportUnsavedWork("record form entry", entryDirty);
  // A transport or profile switch leaves no fetcher for a render. A form with
  // unsaved values stays on the last one until the new one arrives.
  const [lastFetcher, setLastFetcher] = useState(fetcher);
  if (fetcher && fetcher !== lastFetcher) setLastFetcher(fetcher);
  const runnerFetcher = fetcher ?? (entryDirty ? lastFetcher : undefined);

  const available = isBuilderBridgeAvailable();

  useEffect(() => {
    let cancelled = false;
    store
      .list(FORM_SAVED_OBJECT_TYPE)
      .then((objects) => {
        if (!cancelled) setForms(objects.map(toStoredForm).filter((f): f is StoredForm => f !== null));
      })
      .catch((e) => !cancelled && setStatus({ text: `Saved forms failed to load: ${e instanceof Error ? e.message : String(e)}`, error: true }));
    return () => {
      cancelled = true;
    };
  }, [store]);

  const schemaGeneration = useSchemaGeneration();
  useEffect(() => {
    if (!available) return;
    let cancelled = false;
    getBuilderSchema()
      .then((s) => { if (!cancelled) { setSchema(s); setSchemaError(null); } })
      .catch((e) => !cancelled && setSchemaError(e instanceof Error ? e.message : String(e)));
    return () => {
      cancelled = true;
    };
    // Again after each schema reload (another pane's DDL): the design stays, the tables refresh.
  }, [available, schemaGeneration]);

  const sortedTables = useMemo(
    () => (schema ? [...schema.tables].sort((a, b) => a.qualified.localeCompare(b.qualified)) : []),
    [schema],
  );

  const onPickTable = useCallback(
    (qualified: string) => {
      if (!schema || !qualified) return;
      setDef(buildFormFromTable(schema, qualified));
      setActiveId(null);
      setStatus(null);
    },
    [schema],
  );

  const onSave = useCallback(async () => {
    if (!def) return;
    const current = activeId ? forms.find((f) => f.object.id === activeId)?.object ?? null : null;
    const choice = await chooseSaveSlot({ objects: forms.map((f) => f.object), name: def.title, active: current ?? (activeId ? { id: activeId, version: 0 } : null), noun: "form", confirm });
    if ("cancelled" in choice) return;
    if ("refused" in choice) { setStatus({ text: choice.refused, error: true }); return; }
    const { id, version } = choice.slot;
    let saved: SavedObject;
    try {
      saved = await store.put({ id, type: FORM_SAVED_OBJECT_TYPE, name: def.title, definition: def, version });
    } catch (error) {
      // The definition stays on screen so the user can retry or copy it out;
      // what must not happen is reporting success over a write that failed.
      setStatus({ text: error instanceof Error ? error.message : String(error), error: true });
      return;
    }
    const stored = { object: saved, definition: def };
    setForms((current) => [...current.filter((f) => f.object.id !== id), stored]);
    setActiveId(id);
    setStatus({ text: `Saved "${def.title}"` });
  }, [def, activeId, forms, store, confirm]);

  const onLoad = useCallback(
    (id: string) => {
      const found = forms.find((f) => f.object.id === id);
      if (!found) return;
      setDef(found.definition);
      setActiveId(id);
      setStatus({ text: `Loaded "${found.object.name}"` });
    },
    [forms],
  );

  const onDelete = useCallback(async () => {
    if (!activeId) return;
    // Every other pane confirms a delete; this one removed the form on the click.
    const name = forms.find((f) => f.object.id === activeId)?.object.name ?? "this form";
    if (!(await confirm({ title: "Delete form?", description: `Delete the saved form "${name}"? This cannot be undone.`, confirmLabel: "Delete", destructive: true }))) return;
    try {
      await store.remove(FORM_SAVED_OBJECT_TYPE, activeId);
    } catch (error) {
      setStatus({ text: error instanceof Error ? error.message : String(error), error: true });
      return;
    }
    setForms((current) => current.filter((f) => f.object.id !== activeId));
    setActiveId(null);
    setStatus({ text: "Deleted" });
  }, [activeId, store, forms, confirm]);

  // Launch the live runtime for a definition — from the builder (current def) or
  // from the saved-object list (a saved form's stored definition). Routed through
  // the runner's tolerant parser so a stale/partial definition fails safe.
  // The overlay's widget/visible/readOnly hints override the saved definition at
  // run time, so a server-side presentation change applies without re-saving.
  // They load before the runner opens: a field the overlay hides never flashes.
  const onRun = useCallback(async (definition: FormDefinition) => {
    const metadata = await loadFieldMetadata(definition.table).catch(() => undefined);
    setRunningMetadata(metadata);
    setRunningDef(definition);
  }, [loadFieldMetadata]);

  if (!available) {
    return <div style={styles.unavailable}>The form builder is only available in the BifrostQL desktop app.</div>;
  }
  if (schemaError) {
    return <div style={styles.unavailable}>Could not load schema: {schemaError}</div>;
  }
  if (!schema) {
    return <div style={styles.unavailable}>Loading schema…</div>;
  }

  // While the runner covers the builder, the builder is inert: it stayed in the
  // accessibility tree and the tab order behind the overlay, so a screen
  // reader read both forms and Tab walked into hidden controls (UI-041).
  const behindRunner = runningDef && runnerFetcher ? { inert: true, "aria-hidden": true } : {};
  return (
    <div style={styles.root}>
      {dialogs}
      <div style={styles.builderLayer} {...behindRunner}>
      <div style={styles.toolbar}>
        <label style={styles.toolLabel}>
          Table
          <select
            className="bifrost-control"
            value={def?.table ?? ""}
            onChange={(e) => onPickTable(e.target.value)}
          >
            <option value="">Choose a table…</option>
            {sortedTables.map((t) => (
              <option key={t.qualified} value={t.qualified} title={t.qualified}>{tableOptionLabel(t, sortedTables)}</option>
            ))}
          </select>
        </label>

        {forms.length > 0 && (
          <label style={styles.toolLabel}>
            Saved
            <select
              className="bifrost-control"
              value={activeId ?? ""}
              onChange={(e) => e.target.value && onLoad(e.target.value)}
            >
              <option value="">Open a saved form…</option>
              {forms.map((f) => (
                <option key={f.object.id} value={f.object.id}>{f.object.name}</option>
              ))}
            </select>
          </label>
        )}

        <div style={styles.spacer} />
        {def && <button type="button" className="bifrost-btn" onClick={() => void onSave()}>Save</button>}
        {def && fetcher && <button type="button" className="bifrost-btn" onClick={() => void onRun(def)}>Run form</button>}
        {activeId && <button type="button" className="bifrost-btn" onClick={() => void onDelete()}>Delete</button>}
        {status && (
          <span
            style={status.error ? styles.statusError : styles.status}
            role={status.error ? 'alert' : undefined}
          >
            {status.text}
          </span>
        )}
      </div>

      {!def ? (
        <div style={styles.unavailable}>Choose a table to start a form, or open a saved one.</div>
      ) : (
        <div className="bifrost-split" style={styles.split}>
          <div className="bifrost-split__side" style={{ "--bifrost-split-size": `${editorWidth.size}px`, "--bifrost-split-narrow-max": "none", display: "flex", flexDirection: "column" } as React.CSSProperties}>
            <FieldEditor def={def} setDef={setDef} />
          </div>
          <div
            {...editorWidth.separatorProps}
            aria-label="Resize form editor"
            className="bifrost-resize-handle bifrost-resize-handle--col"
          />
          <FormPreview def={def} />
        </div>
      )}
      </div>

      {runningDef && runnerFetcher && (
        <div style={styles.runnerOverlay}>
          <FormRunnerHost
            fetcher={runnerFetcher}
            definition={parseFormDefinition(runningDef) ?? runningDef}
            fieldMetadata={runningMetadata}
            onClose={() => setRunningDef(null)}
            onUnsavedChange={setEntryDirty}
          />
        </div>
      )}
    </div>
  );
}

function FieldEditor({
  def,
  setDef,
}: {
  def: FormDefinition;
  setDef: React.Dispatch<React.SetStateAction<FormDefinition | null>>;
}) {
  return (
    <div style={styles.editor}>
      <div style={styles.editorHeader}>
        <label style={styles.toolLabel}>
          Title
          <input
            style={styles.input}
            value={def.title}
            onChange={(e) => setDef((d) => (d ? setTitle(d, e.target.value) : d))}
          />
        </label>
        <label style={styles.toolLabel}>
          Columns
          <select
            style={styles.select}
            value={def.columns}
            onChange={(e) => setDef((d) => (d ? setLayoutColumns(d, Number(e.target.value)) : d))}
          >
            {[1, 2, 3, 4].map((n) => <option key={n} value={n}>{n}</option>)}
          </select>
        </label>
      </div>

      <table style={styles.fieldTable}>
        <thead>
          <tr>
            <th style={styles.th}>Show</th>
            <th style={styles.th}>Column</th>
            <th style={styles.th}>Label</th>
            <th style={styles.th}>Control</th>
            <th style={styles.th}>Read-only</th>
            <th style={styles.th}>Order</th>
          </tr>
        </thead>
        <tbody>
          {def.fields.map((f) => (
            <tr key={f.column}>
              <td style={styles.td}>
                <input
                  type="checkbox"
                  checked={f.include}
                  aria-label={`Show ${f.column}`}
                  onChange={() => setDef((d) => (d ? toggleField(d, f.column) : d))}
                />
              </td>
              <td style={styles.td}><code>{f.column}</code>{f.required && <span style={styles.req}> *</span>}</td>
              <td style={styles.td}>
                <input
                  style={styles.input}
                  value={f.label}
                  aria-label={`Label for ${f.column}`}
                  onChange={(e) => setDef((d) => (d ? setFieldLabel(d, f.column, e.target.value) : d))}
                />
              </td>
              <td style={styles.td}>
                <select
                  style={styles.select}
                  value={f.control}
                  aria-label={`Control for ${f.column}`}
                  onChange={(e) => setDef((d) => (d ? setFieldControl(d, f.column, e.target.value as FormControlType) : d))}
                >
                  {CONTROL_OPTIONS.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
                </select>
              </td>
              <td style={styles.td}>
                <input
                  type="checkbox"
                  checked={f.readOnly}
                  aria-label={`Read-only ${f.column}`}
                  onChange={(e) => setDef((d) => (d ? setFieldReadOnly(d, f.column, e.target.checked) : d))}
                />
              </td>
              <td style={styles.td}>
                <button type="button" style={styles.iconBtn} title="Move up" aria-label={`Move ${f.column} up`} onClick={() => setDef((d) => (d ? moveField(d, f.column, -1) : d))}>↑</button>
                <button type="button" style={styles.iconBtn} title="Move down" aria-label={`Move ${f.column} down`} onClick={() => setDef((d) => (d ? moveField(d, f.column, 1) : d))}>↓</button>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {(def.subforms?.length ?? 0) > 0 && (
        <section style={styles.subforms} aria-label="Related records">
          {/* h2: the pane's headings start at 2 under the app's h1; an h3 here
              skipped a level (UI-041). */}
          <h2 style={styles.subformTitle}>Related records</h2>
          {def.subforms!.map((subform) => (
            <label key={subform.relationship} style={styles.subformRow}>
              <span>{subform.label}</span>
              <select
                style={styles.select}
                value={subform.mode}
                aria-label={`Display ${subform.label} as`}
                onChange={(e) => setDef((d) => d ? setSubformMode(d, subform.relationship, e.target.value as "grid" | "stacked") : d)}
              >
                <option value="grid">Grid</option>
                <option value="stacked">Stacked</option>
              </select>
            </label>
          ))}
        </section>
      )}
    </div>
  );
}

function FormPreview({ def }: { def: FormDefinition }) {
  const fields = visibleFields(def);
  return (
    <div className="bifrost-split__main" style={styles.preview}>
      <div style={styles.previewCard}>
        <h2 style={styles.previewTitle}>{def.title}</h2>
        <div style={{ ...styles.previewGrid, gridTemplateColumns: `repeat(${def.columns}, minmax(0, 1fr))` }}>
          {fields.map((f) => (
            <label key={f.column} style={styles.previewField}>
              <span style={styles.previewLabel}>
                {f.label}{f.required && <span style={styles.req}> *</span>}
              </span>
              {renderControl(f.control, f.readOnly)}
            </label>
          ))}
          {fields.length === 0 && <p style={styles.muted}>No fields included — check some on the left.</p>}
        </div>
      </div>
    </div>
  );
}

function renderControl(control: FormControlType, readOnly: boolean): React.ReactNode {
  // Preview is non-bound: controls are disabled until the record runtime lands.
  const common = { disabled: true, style: styles.control } as const;
  switch (control) {
    case "checkbox":
      return <input type="checkbox" disabled style={styles.checkbox} />;
    case "textarea":
      return <textarea {...common} rows={3} placeholder={readOnly ? "(read-only)" : ""} />;
    case "number":
      return <input {...common} type="number" placeholder={readOnly ? "(read-only)" : ""} />;
    case "date":
      return <input {...common} type="date" />;
    case "datetime":
      return <input {...common} type="datetime-local" />;
    case "select":
      return <select {...common}><option>—</option></select>;
    default:
      return <input {...common} type="text" placeholder={readOnly ? "(read-only)" : ""} />;
  }
}

const styles: Record<string, React.CSSProperties> = {
  root: { display: "flex", flexDirection: "column", height: "100%", minHeight: 0, position: "relative" },
  toolbar: { display: "flex", alignItems: "flex-end", gap: 12, padding: "8px 12px", borderBottom: "1px solid var(--ui-border)", flexWrap: "wrap" },
  toolLabel: { display: "flex", flexDirection: "column", gap: 2, fontSize: 12, color: "var(--ui-muted-foreground)" },
  spacer: { flex: 1 },
  builderLayer: { display: "flex", flexDirection: "column", flex: 1, minHeight: 0 },
  // The editor/preview row: .bifrost-split stacks it in a narrow window (A-05).
  split: {},
  editor: { flex: 1, minWidth: 0, overflow: "auto", padding: 12 },
  editorHeader: { display: "flex", gap: 16, marginBottom: 12, flexWrap: "wrap" },
  fieldTable: { width: "100%", borderCollapse: "collapse", fontSize: 13 },
  subforms: { marginTop: 18, borderTop: "1px solid var(--ui-border)", paddingTop: 10 },
  subformTitle: { margin: "0 0 8px", fontSize: 13 },
  subformRow: { display: "flex", alignItems: "center", justifyContent: "space-between", gap: 12, fontSize: 13, padding: "4px 0" },
  th: { textAlign: "left", padding: "4px 6px", borderBottom: "1px solid var(--ui-border)", color: "var(--ui-muted-foreground)", fontWeight: 600, whiteSpace: "nowrap" },
  td: { padding: "4px 6px", borderBottom: "1px solid var(--ui-border)", verticalAlign: "middle" },
  preview: { overflow: "auto", padding: 16, background: "var(--ui-background)" },
  previewCard: { background: "var(--ui-card)", color: "var(--ui-card-foreground)", border: "1px solid var(--ui-border)", borderRadius: 8, padding: 20, maxWidth: 720, margin: "0 auto" },
  previewTitle: { margin: "0 0 16px", fontSize: 18 },
  previewGrid: { display: "grid", gap: 14 },
  previewField: { display: "flex", flexDirection: "column", gap: 4, minWidth: 0 },
  previewLabel: { fontSize: 12, fontWeight: 600, color: "var(--ui-card-foreground)" },
  control: { padding: "6px 8px", border: "1px solid var(--ui-border)", borderRadius: 6, font: "inherit", fontSize: 13, background: "var(--ui-background)", color: "inherit" },
  checkbox: { width: 16, height: 16 },
  input: { padding: "4px 6px", border: "1px solid var(--ui-border)", borderRadius: 6, font: "inherit", fontSize: 13 },
  select: { padding: "4px 6px", border: "1px solid var(--ui-border)", borderRadius: 6, font: "inherit", fontSize: 13, background: "var(--ui-background)", color: "inherit" },
  iconBtn: { border: "1px solid var(--ui-border)", background: "transparent", borderRadius: 4, padding: "0 6px", cursor: "pointer", font: "inherit", marginRight: 2 },
  status: { fontSize: 12, color: "var(--status-success-text)" },
  statusError: { fontSize: 12, color: "var(--status-danger-text)" },
  req: { color: "var(--status-danger-text)" },
  muted: { color: "var(--ui-muted-foreground)", fontSize: 13 },
  unavailable: { padding: 24, color: "var(--ui-muted-foreground)" },
  runnerOverlay: { position: "absolute", inset: 0, background: "var(--ui-background)", color: "var(--ui-foreground)", zIndex: 20, display: "flex", flexDirection: "column" },
};
