import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { SavedObject } from "@standardbeagle/edit-db";
import { SavedObjectConflictError } from "@standardbeagle/edit-db";
import { bridgeErrorText } from "../lib/native-bridge";
import {
  getBuilderSchema,
  buildSql,
  buildAndExec,
  isBuilderBridgeAvailable,
  namedTablesFromBuilder,
  type BuilderSchema,
  type BuildAndExecResult,
} from "../lib/builder-bridge";
import type { VisualFilterOperator, VisualJoin, VisualJoinType, VisualSort } from "../lib/visual-query";
import { findBuilderTable } from "../lib/table-identity";
import { ResultGrid } from "../ResultGrid";
import { TablePalette } from "./TablePalette";
import { DesignCanvas } from "./DesignCanvas";
import { JoinEditor } from "./JoinEditor";
import { joinLabel } from "./table-label";
import { CriteriaGrid } from "./CriteriaGrid";
import {
  emptyDesignerState,
  addTable,
  addTableWithAutoJoin,
  removeTable,
  toggleColumnShow,
  setColumnSort,
  setColumnCriterion,
  parseCriterionValue,
  addJoin,
  removeJoin,
  setJoinType,
  toSpec,
  toFilter,
  tableRef,
  setRowLimit,
  m2mJoinPlans,
  applyM2mJoinPlan,
  type DesignerState,
  type M2mJoinPlan,
} from "./designer-state";
import { resolveDesignerSource } from "../lib/visual-filter";
import {
  serializeQuery,
  parseQueryDefinition,
  detectSchemaDrift,
  describeDrift,
  hasDrift,
  type SavedQueryDefinition,
  type SchemaDrift,
} from "./saved-query";
import { savedQueryStore, SAVED_QUERY_TYPE, listSavedQueries, newQueryId } from "./saved-query-store";
import { chooseSaveSlot, findNameClash } from "../lib/saved-names";
import { useDialogs } from "../lib/dialogs";
import { useReportUnsavedWork } from "../lib/unsaved-work";
import { useSchemaGeneration } from "../lib/schema-reload";
import { rowCount } from "../lib/plural";
import { IntegerInput } from "../lib/IntegerInput";

/** The saved query currently open in the designer (id is stable across renames). */
interface ActiveQuery {
  id: string;
  name: string;
  /** Store version, echoed back on save for optimistic-concurrency detection. */
  version: number;
}

export interface QueryBuilderPaneProps {
  /** A saved query the shell's nav asked us to open. */
  openRequest?: SavedObject | null;
  /**
   * Fired once the open request has been consumed (opened, declined, or
   * rejected). The shell clears it, so a later unmount/remount of this pane
   * cannot replay a stale request and resurrect a deleted or superseded query.
   */
  onOpenHandled?: () => void;
  /** Reports which saved query is open (or null) so the nav can highlight it. */
  onActiveChange?: (id: string | null) => void;
  /** Fired after a save/rename/delete so the nav refetches its list. */
  onStoreChanged?: () => void;
  /**
   * "Edit as query": a table the shell asked us to seed a FRESH design from.
   * The table's GraphQL name (what the grid knows) or its qualified
   * "schema.name". One-shot like `openRequest`.
   */
  seedTable?: string | null;
  /** Fired once the seed has been consumed or declined, so a pane remount cannot replay it. */
  onSeedHandled?: () => void;
}

/**
 * The Access-style visual query builder pane: palette + canvas + join editor +
 * criteria grid, with View SQL (build-sql preview) and Run (build-and-exec into
 * the shared result grid). Photino-only; in a browser the bridge is absent and a
 * notice is shown.
 *
 * Designs persist as `type: 'query'` saved objects. Opening one restores the
 * design and diffs its schema fingerprint against the live schema: broken
 * references open the query in degraded mode (running is blocked, the definition
 * is left exactly as stored) so the user — not the app — decides the repair.
 */
export function QueryBuilderPane({
  openRequest,
  onOpenHandled,
  onActiveChange,
  onStoreChanged,
  seedTable,
  onSeedHandled,
}: QueryBuilderPaneProps = {}) {
  const [schema, setSchema] = useState<BuilderSchema | null>(null);
  const [schemaError, setSchemaError] = useState<string | null>(null);
  const [state, setState] = useState<DesignerState>(emptyDesignerState);
  // The design as last rendered, for handlers that run after an await.
  const stateRef = useRef(state);
  useLayoutEffect(() => {
    stateRef.current = state;
  }, [state]);
  const [ambiguous, setAmbiguous] = useState<VisualJoin[]>([]);
  const [m2mPlans, setM2mPlans] = useState<M2mJoinPlan[]>([]);
  const [sqlPreview, setSqlPreview] = useState<string | null>(null);
  const [result, setResult] = useState<BuildAndExecResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [running, setRunning] = useState(false);
  // The query the SQL preview / result on screen came from. A design changed
  // since (a table added, a column ticked) left the previous run's SQL and rows
  // under the new design with only the unsaved dot to tell them apart.
  const [outputSpec, setOutputSpec] = useState<string | null>(null);

  // Saved-query session: what's open, what was last persisted, and whether the
  // stored design still matches the live schema.
  const [active, setActive] = useState<ActiveQuery | null>(null);
  const [savedDefinition, setSavedDefinition] = useState<SavedQueryDefinition | null>(null);
  const [savedSnapshot, setSavedSnapshot] = useState<string | null>(null);
  // A status line speaks for the design it was set on: "Saved "X"." beside the
  // unsaved dot, after an edit, read as saved (R2-07). It is kept with the
  // design's JSON and shown only while the design still matches.
  const [statusEntry, setStatusEntry] = useState<{ text: string; design: string } | null>(null);

  const available = isBuilderBridgeAvailable();
  // In-app confirm/prompt (UI-040): these were window.confirm/window.prompt.
  const { confirm, prompt, dialogs } = useDialogs();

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

  const design = useMemo(() => JSON.stringify(state), [state]);
  const dirty = useMemo(() => {
    if (savedSnapshot === null) return state.tables.length > 0;
    return design !== savedSnapshot;
  }, [state, design, savedSnapshot]);
  const status = statusEntry !== null && statusEntry.design === design ? statusEntry.text : null;
  const setStatus = useCallback((text: string | null) => {
    setStatusEntry(text === null ? null : { text, design: JSON.stringify(stateRef.current) });
  }, []);
  useReportUnsavedWork("query builder design", dirty);

  // Degraded mode: the design on the canvas references something the database no
  // longer has. Derived from the state itself — never from a stored fingerprint,
  // which could disagree with the state and only ever by under-reporting. So a
  // query saved by an older build, or with a truncated fingerprint, still opens
  // degraded; and once the user edits the offending references away, the design
  // is runnable again. Building SQL from a drifted design would fail anyway, so
  // Run/View SQL are blocked; Save/Save-as are blocked too, so the one action
  // that writes a broken design back to the store isn't the one left open.
  const drift: SchemaDrift | null = useMemo(
    () => (schema ? detectSchemaDrift(serializeQuery(state), schema) : null),
    [state, schema],
  );
  const degraded = drift !== null && hasDrift(drift);
  // Nothing to save: an empty canvas that isn't attached to a saved query.
  const empty = state.tables.length === 0 && active === null;

  // Open a saved query: restore the design exactly as stored, after confirming
  // any unsaved edits may be discarded. Consumed one-shot (onOpenHandled) so a
  // pane switch cannot replay it. Never rewrites the definition to "fix" it.
  useEffect(() => {
    if (!openRequest || !schema) return;
    // Consumed at once, before any question: the shell clears the request, so
    // this effect cannot re-fire (and re-ask) while the dialog is open.
    const request = openRequest;
    onOpenHandled?.();
    const definition = parseQueryDefinition(request.definition);
    if (!definition) {
      setError(`"${request.name}" is not a saved visual query this version can open.`);
      return;
    }
    const open = () => {
      setState(definition.state);
      setSavedDefinition(definition);
      setSavedSnapshot(JSON.stringify(definition.state));
      setActive({ id: request.id, name: request.name, version: request.version });
      setAmbiguous([]);
      setM2mPlans([]);
      setSqlPreview(null);
      setResult(null);
      setError(null);
      setStatus(null);
      onActiveChange?.(request.id);
    };
    if (!dirty) { open(); return; }
    void confirm({ title: "Discard unsaved changes?", description: `The design on the canvas has unsaved changes. Discard them and open "${request.name}"?`, confirmLabel: "Discard and open", destructive: true })
      .then((ok) => { if (ok) open(); });
    // `dirty` is read to guard the discard; the request is consumed on the first
    // run, so this cannot re-fire for the same request when dirty later changes.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [openRequest, schema, onActiveChange, onOpenHandled]);

  // "Edit as query" seed: start a FRESH design on the named table (auto-join has
  // nothing to join against on an empty canvas, so plain addTable suffices).
  // Consumed one-shot exactly like openRequest; unsaved edits are confirmed
  // before being discarded, and an unknown table is an explicit error — the
  // grid's GraphQL-flavored name and the builder's qualified name are different
  // name spaces, so a silent miss here would read as a dead click. A bare name
  // two schemas share is a miss too, never the first listed table.
  useEffect(() => {
    if (!seedTable || !schema) return;
    // The grid seeds by GraphQL name (unique per table). A qualified
    // "schema.name", or a bare DB name only one schema defines, is accepted too.
    const match =
      schema.tables.find((t) => t.graphQlName === seedTable) ??
      findBuilderTable(schema.tables, seedTable);
    onSeedHandled?.();
    if (!match) {
      setError(`Table '${seedTable}' was not found in the query builder schema.`);
      return;
    }
    const seed = () => {
      const seeded = addTable(emptyDesignerState, match.qualified);
      setState(seeded);
      setSavedDefinition(null);
      // The seeded design is the baseline: until the user changes it there is
      // nothing to discard (a null snapshot counted any table as unsaved work).
      setSavedSnapshot(JSON.stringify(seeded));
      setActive(null);
      setAmbiguous([]);
      setM2mPlans([]);
      setSqlPreview(null);
      setResult(null);
      setError(null);
      setStatus(null);
      onActiveChange?.(null);
    };
    if (!dirty) { seed(); return; }
    void confirm({ title: "Discard unsaved changes?", description: `The design on the canvas has unsaved changes. Discard them and start a query on "${match.qualified}"?`, confirmLabel: "Discard and start", destructive: true })
      .then((ok) => { if (ok) seed(); });
    // `dirty` guards the discard only; the seed is consumed on first run.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [seedTable, schema, onActiveChange, onSeedHandled]);

  /** Persists the given definition under `id`/`name`; returns false when it failed. */
  const persist = useCallback(
    async (id: string, name: string, version: number, definition: SavedQueryDefinition): Promise<boolean> => {
      try {
        const stored = await savedQueryStore.put({
          id,
          type: SAVED_QUERY_TYPE,
          name,
          definition,
          version,
        });
        setActive({ id: stored.id, name: stored.name, version: stored.version });
        setSavedDefinition(definition);
        setSavedSnapshot(JSON.stringify(definition.state));
        setError(null);
        setStatus(`Saved "${stored.name}".`);
        onActiveChange?.(stored.id);
        onStoreChanged?.();
        return true;
      } catch (e) {
        setStatus(null);
        setError(
          e instanceof SavedObjectConflictError
            ? `"${name}" was changed elsewhere. Reopen it before saving to avoid overwriting that change.`
            : errMsg(e),
        );
        return false;
      }
    },
    [onActiveChange, onStoreChanged],
  );

  const onSaveAs = useCallback(async () => {
    const name = await prompt({ title: "Save query as", label: "Query name", initialValue: active ? `${active.name} copy` : "Untitled query", confirmLabel: "Save" });
    if (name === null || name.trim() === "") return;
    // A new object (fresh id, version 0), unless the name is taken and the
    // user chooses to replace the query that has it.
    let existing: SavedObject[];
    try { existing = await listSavedQueries(); } catch (e) { setError(errMsg(e)); return; }
    const choice = await chooseSaveSlot({ objects: existing, name, active: null, noun: "saved query", confirm, newId: newQueryId });
    if ("cancelled" in choice) return;
    if ("refused" in choice) { setError(choice.refused); return; }
    await persist(choice.slot.id, name.trim(), choice.slot.version, serializeQuery(state));
  }, [active, state, persist, prompt, confirm]);

  const onSave = useCallback(async () => {
    if (!active) {
      await onSaveAs();
      return;
    }
    await persist(active.id, active.name, active.version, serializeQuery(state));
  }, [active, state, persist, onSaveAs]);

  // Rename keeps the id — and the stored definition — so a rename can never
  // smuggle in unsaved design edits (or auto-repair a drifted definition).
  const onRename = useCallback(async () => {
    if (!active || !savedDefinition) return;
    const name = await prompt({ title: "Rename query", label: "Query name", initialValue: active.name, confirmLabel: "Rename" });
    if (name === null || name.trim() === "" || name.trim() === active.name) return;
    let existing: SavedObject[];
    try { existing = await listSavedQueries(); } catch (e) { setError(errMsg(e)); return; }
    const clash = findNameClash(existing, name, active.id);
    if (clash) { setError(`Another saved query is already named "${clash.name}". Choose a different name.`); return; }
    await persist(active.id, name.trim(), active.version, savedDefinition);
  }, [active, savedDefinition, persist, prompt]);

  const onDelete = useCallback(async () => {
    if (!active) return;
    if (!(await confirm({ title: "Delete saved query?", description: `Delete the saved query "${active.name}"? This cannot be undone.`, confirmLabel: "Delete", destructive: true }))) return;
    try {
      await savedQueryStore.remove(SAVED_QUERY_TYPE, active.id);
    } catch (e) {
      setError(errMsg(e));
      return;
    }
    // The design stays on the canvas — deleting the saved copy shouldn't throw
    // away the work in front of the user — but it is no longer attached to one.
    setActive(null);
    setSavedDefinition(null);
    setSavedSnapshot(null);
    setError(null);
    setStatus(`Deleted "${active.name}". The design is still open, unsaved.`);
    onActiveChange?.(null);
    onStoreChanged?.();
  }, [active, onActiveChange, onStoreChanged, confirm]);

  const onAddTable = useCallback(
    (qualified: string) => {
      if (!schema) return;
      const { state: next, ambiguous: amb } = addTableWithAutoJoin(state, schema, qualified);
      setState(next);
      setAmbiguous(amb);
      // Offer many-to-many bridges to the new table only when no direct FK join
      // was auto-applied or pending — the direct path takes precedence.
      const directJoined = next.joins.length > state.joins.length;
      const newRef = tableRef(next.tables[next.tables.length - 1]);
      setM2mPlans(!directJoined && amb.length === 0 ? m2mJoinPlans(next, schema, newRef) : []);
    },
    [schema, state]
  );

  const onRemoveTable = useCallback(
    (ref: string) => {
      const next = removeTable(state, ref);
      setState(next);
      // An offer that names the removed table would join to nothing.
      const names = (j: VisualJoin) => j.leftTable === ref || j.rightTable === ref;
      setAmbiguous((offers) => offers.filter((j) => !names(j)));
      setM2mPlans((plans) => plans.filter((plan) => !plan.joins.some(names)));
      // An emptied canvas starts a new design: left attached to the saved query,
      // Save would overwrite it with whatever is built next.
      if (next.tables.length === 0 && active !== null) {
        setActive(null);
        setSavedDefinition(null);
        setSavedSnapshot(null);
        onActiveChange?.(null);
      }
    },
    [state, active, onActiveChange],
  );

  const onSetCriterion = useCallback(
    (ref: string, column: string, orIndex: number, operator: VisualFilterOperator, text: string) => {
      const clear = operator !== "_null" && text.trim() === "";
      setState((s) =>
        setColumnCriterion(s, ref, column, orIndex, clear ? null : { operator, value: parseCriterionValue(operator, text) })
      );
    },
    []
  );

  const currentSpec = useMemo(() => JSON.stringify(toSpec(state)), [state]);
  const stale = (sqlPreview !== null || result !== null) && outputSpec !== currentSpec;

  const onViewSql = useCallback(async () => {
    setError(null);
    try {
      const spec = toSpec(state);
      const built = await buildSql(spec);
      setSqlPreview(built.sql);
      setResult(null);
      setOutputSpec(JSON.stringify(spec));
    } catch (e) {
      setSqlPreview(null);
      setError(errMsg(e));
    }
  }, [state]);

  const onRun = useCallback(async () => {
    if (running) return;
    setRunning(true);
    setError(null);
    try {
      const spec = toSpec(state);
      const res = await buildAndExec(spec);
      setResult(res);
      setSqlPreview(res.sql);
      setOutputSpec(JSON.stringify(spec));
    } catch (e) {
      setResult(null);
      setError(errMsg(e));
    } finally {
      setRunning(false);
    }
  }, [state, running]);

  if (!available) {
    return (
      <div className="qbe bifrost-split__main" style={styles.unavailable}>
        The visual query builder is only available in the BifrostQL desktop app.
      </div>
    );
  }

  if (schemaError) {
    return <div className="qbe bifrost-split__main" style={styles.unavailable}>Could not load schema: {schemaError}</div>;
  }

  if (!schema) {
    return <div className="qbe bifrost-split__main" style={styles.unavailable}>Loading schema…</div>;
  }

  return (
    <div className="qbe bifrost-split__main" style={styles.root}>
      {dialogs}
      {degraded && drift && (
        <div role="alert" style={styles.drift}>
          <strong>This saved query no longer matches the database.</strong>
          <span>
            {describeDrift(drift).join(", ")} {drift.missingTables.length + drift.missingColumns.length === 1 ? "is" : "are"} gone.
            The saved definition was left untouched — edit the design to repair it, then save.
          </span>
        </div>
      )}

      <div className="bifrost-split" style={styles.top}>
        <TablePalette schema={schema} onAddTable={onAddTable} />
        <div className="bifrost-split__main" style={styles.canvasCol}>
          <DesignCanvas
            state={state}
            schema={schema}
            onToggleColumn={(ref, col) => setState((s) => toggleColumnShow(s, ref, col))}
            onRemoveTable={onRemoveTable}
          />
          {ambiguous.length > 0 && (
            <div style={styles.ambiguous} className="bifrost-controls" role="alert">
              <span>Multiple join paths — pick one:</span>
              {ambiguous.map((j, i) => (
                <button
                  key={i}
                  type="button"
                  onClick={() => {
                    setState((s) => addJoin(s, j));
                    setAmbiguous([]);
                  }}
                >
                  {joinLabel(j, schema?.tables ?? [])}
                </button>
              ))}
              <button type="button" onClick={() => setAmbiguous([])}>Dismiss</button>
            </div>
          )}
          {m2mPlans.length > 0 && (
            <div style={styles.ambiguous} className="bifrost-controls" role="alert">
              <span>Many-to-many — join through the junction table:</span>
              {m2mPlans.map((plan, i) => (
                <button
                  key={i}
                  type="button"
                  onClick={() => {
                    setState((s) => applyM2mJoinPlan(s, plan));
                    setM2mPlans([]);
                  }}
                >
                  via {plan.junctionTable}
                </button>
              ))}
              <button type="button" onClick={() => setM2mPlans([])}>Dismiss</button>
            </div>
          )}
          <JoinEditor
            state={state}
            schema={schema}
            onAddJoin={(j) => setState((s) => addJoin(s, j))}
            onRemoveJoin={(i) => setState((s) => removeJoin(s, i))}
            onSetJoinType={(i, t: VisualJoinType) => setState((s) => setJoinType(s, i, t))}
          />
          <CriteriaGrid
            state={state}
            onSetSort={(ref, col, sort: VisualSort) => setState((s) => setColumnSort(s, ref, col, sort))}
            onToggleShow={(ref, col) => setState((s) => toggleColumnShow(s, ref, col))}
            onSetCriterion={onSetCriterion}
          />
        </div>
      </div>

      <div style={styles.toolbar} className="bifrost-qbe-toolbar">
        <span style={styles.name}>
          {active ? active.name : "Untitled query"}
          {dirty && (
            <span style={styles.dirty} title="Unsaved changes" role="img" aria-label="Unsaved changes">
              •
            </span>
          )}
        </span>
        <button
          type="button"
          onClick={() => void onSave()}
          disabled={degraded || empty || (!dirty && active !== null)}
          title={degraded ? DEGRADED_SAVE_HINT : undefined}
          className="bifrost-btn"
        >
          Save
        </button>
        <button
          type="button"
          onClick={() => void onSaveAs()}
          disabled={degraded || empty}
          title={degraded ? DEGRADED_SAVE_HINT : undefined}
          className="bifrost-btn"
        >
          Save as…
        </button>
        <button type="button" onClick={() => void onRename()} disabled={!active} className="bifrost-btn">Rename</button>
        <button type="button" onClick={() => void onDelete()} disabled={!active} className="bifrost-btn">Delete</button>

        <span style={styles.spacer} />

        <label style={styles.limitLabel}>
          Row limit
          <IntegerInput
            min={1}
            allowBlank
            fieldName="Row limit"
            placeholder="server cap"
            aria-label="Row limit"
            value={state.rowLimit}
            onValueChange={(n) => setState((s) => setRowLimit(s, n))}
            className="bifrost-control bifrost-qbe-limit"
          />
        </label>
        <button type="button" onClick={() => void onViewSql()} disabled={degraded} className="bifrost-btn">View SQL</button>
        <button type="button" onClick={() => void onRun()} disabled={running || degraded} className="bifrost-btn bifrost-btn--primary">
          {running ? "Running…" : "Run"}
        </button>
        <button
          type="button"
          onClick={() => {
            // The chart source is the table's GRAPHQL name (the designer holds
            // DB names, which differ once sanitized, prefixed or deduped across
            // schemas) and must CARRY the designer's filter, keyed by GraphQL
            // field names: a chart that quietly drops the filter the builder
            // shows is a chart that lies. Failures surface as the pane's error.
            if (state.tables.length !== 1 || state.joins.length !== 0) return;
            try {
              const source = resolveDesignerSource(state.tables[0], state.filter ?? toFilter(state), namedTablesFromBuilder(schema));
              window.dispatchEvent(new CustomEvent("bifrostql:visualize", {
                detail: { table: source.table, filter: source.filter, filterType: source.filterType },
              }));
            } catch (reason) {
              setError(reason instanceof Error ? reason.message : String(reason));
            }
          }}
          disabled={!result || stale || state.tables.length !== 1 || state.joins.length !== 0}
          title={state.tables.length === 1 && state.joins.length === 0 ? "Visualize this result as a server aggregate chart" : "Charts require one source table and no joins"}
          className="bifrost-btn"
        >
          Visualize
        </button>
        {result && (
          <span style={styles.status}>
            {rowCount(result.rows.length)}{result.truncated ? " (truncated)" : ""}
          </span>
        )}
        {!result && status && <span style={styles.status}>{status}</span>}
      </div>

      {error && <div role="alert" style={styles.error}>{error}</div>}
      {!error && stale && (
        <div role="status" style={styles.stale}>
          The design changed since this ran. Run it again to see its SQL and rows.
        </div>
      )}
      {/* The ResultGrid fills the rest of the pane; an SQL preview alone (or
          nothing) takes only its own height, as before this wrapper. */}
      <div style={{ ...styles.output, flex: result && result.columns.length > 0 ? "1 1 0" : "0 1 auto", ...(stale ? styles.staleOutput : null) }} data-testid="builder-output" data-stale={stale || undefined}>
        {!error && sqlPreview && <pre style={styles.sql}>{sqlPreview}</pre>}
        {!error && result && result.columns.length > 0 && (
          <ResultGrid columns={result.columns} rows={result.rows} />
        )}
      </div>
    </div>
  );
}

const DEGRADED_SAVE_HINT =
  "Repair the broken references before saving — saving now would store a design the database can no longer run.";

function errMsg(e: unknown): string {
  return bridgeErrorText(e);
}

const styles: Record<string, React.CSSProperties> = {
  // Flex sizing from .bifrost-split__main / .bifrost-split (app.css): the narrow-window rule (A-04).
  root: { display: "flex", flexDirection: "column", height: "100%" },
  top: { borderBottom: "1px solid var(--ui-border)" },
  canvasCol: { display: "flex", flexDirection: "column", overflow: "auto" },
  ambiguous: { display: "flex", gap: 8, alignItems: "center", flexWrap: "wrap", padding: "6px 12px", background: "var(--status-warning-surface)", borderTop: "1px solid var(--status-warning-border)", color: "var(--status-warning-text)", fontSize: 12 },
  drift: { display: "flex", flexDirection: "column", gap: 4, padding: "8px 12px", background: "var(--status-warning-surface)", borderBottom: "1px solid var(--status-warning-border)", color: "var(--status-warning-text)", fontSize: 12 },
  toolbar: { display: "flex", flexWrap: "wrap", alignItems: "center", gap: 8, padding: "8px 12px" },
  name: { fontSize: 13, fontWeight: 600, marginRight: 4 },
  dirty: { color: "var(--status-warning-text)", marginLeft: 4, fontSize: 16, lineHeight: 1 },
  stale: { padding: "6px 12px", background: "var(--status-warning-surface)", borderTop: "1px solid var(--status-warning-border)", color: "var(--status-warning-text)", fontSize: 12 },
  output: { display: "flex", flexDirection: "column", minHeight: 0 },
  staleOutput: { opacity: 0.45 },
  spacer: { flex: 1 },
  status: { fontSize: 12, color: "var(--ui-muted-foreground)" },
  limitLabel: { display: "inline-flex", flexWrap: "wrap", alignItems: "center", gap: 6, fontSize: 12, color: "var(--text-secondary)" },
  sql: { margin: "0 12px 12px", padding: 12, background: "var(--ui-secondary)", color: "var(--ui-foreground)", border: "1px solid var(--ui-border)", borderRadius: 6, fontFamily: "var(--font-mono, monospace)", fontSize: 12, whiteSpace: "pre-wrap", overflow: "auto" },
  error: { color: "var(--status-danger-text)", background: "var(--status-danger-surface)", border: "1px solid var(--status-danger-border)", borderRadius: 6, padding: 12, margin: "0 12px 12px", fontFamily: "var(--font-mono, monospace)", fontSize: 12, whiteSpace: "pre-wrap" },
  unavailable: { padding: 24, color: "var(--ui-muted-foreground)" },
};
