/**
 * Runtime renderer for a saved form (task 2.2).
 *
 * Binds a {@link FormDefinition} — the builder's output — to live data over its
 * one table: browse records (first/prev/next/last + jump-to-PK), create/update/
 * delete through the shipped mutation hooks, client validation via
 * field-validation, and definition-driven widgets that honour read-only/visible.
 *
 * Everything routes through `useFetcher()` (via useSchema / useTableMutation /
 * useDeleteMutation and the browse query), so the desktop shell's HTTP↔binary
 * transport toggle covers the runner exactly as it covers the editor. All PK
 * handling goes through row-id.ts / query-builder.ts, so composite primary keys
 * work without any first-key-only shortcut.
 */

import { useCallback, useId, useMemo, useState } from 'react';
import { DISABLED_DIM, DISABLED_FILL } from '@/components/ui/button';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { validationMessage } from '@bifrostql/react';
import { useFetcher } from '../common/fetcher';
import { useEditorCacheScope, useEditorQueryKey } from '../lib/query-keys';
import { invalidateAfterTableWrite, refreshTableData, rereadShownRows } from '../lib/invalidate';
import { concurrencyTokenOf, isStaleRowError, tokenSelection } from '../lib/concurrency-token';
import { StaleRowNotice } from './stale-row-notice';
import { useSchema } from '../hooks/useSchema';
import { useTableMutation } from '../hooks/useTableMutation';
import { useDeleteMutation } from '../hooks/useDeleteMutation';
import { tableWriteAccess } from '../lib/table-access';
import type { Column, Join, SchemaContextValue, Table } from '../types/schema';
import {
  rowIdOf,
  pkFilterFor,
  parsePkRoute,
  buildPkEqFilter,
  encodePkRoute,
  pkColumnsOf,
  type PkFilter,
} from '../lib/row-id';
import { assertGraphQlName, buildSingleRowQuery } from '../lib/query-builder';
import { labelFieldMessage, validateFieldValue } from '../lib/field-validation';
import { changedFields, dbSuppliesInsertValue, isFieldRequired, isUntouched } from '../lib/mutation-payload';
import { isDateColumn, toDateInputValue } from '../lib/date-input';
import { isExactScalar, isIntegerScalar } from '../lib/scalar-types';
import { fkDestinationColumnFor, isComposite, isFkMember } from '../lib/fk';
import { cutListText } from './fk-list-search';
import { storedRefText, useTableRef, useTableRefValue, type TableRefValue } from '../hooks/useTableRef';
import { useExactNumberField } from '../hooks/useExactNumberField';
import {
  visibleFields,
  type FormDefinition,
  type FormField,
} from '../lib/form-definition';
import {
  resolveWidget,
  plainControl,
  controlRender,
  type FieldWidgetHint,
} from '../lib/form-widget';
import { nextIndex, canNavigate, positionLabel, keyPositionLabel, type NavDirection } from '../lib/form-runner-nav';
import { FormSubformPanel } from './form-subform';
import { ConfirmDialog } from './confirm-dialog';
import { useRovingToolbar } from '../hooks/useRovingToolbar';
import { UnsavedEditsProvider, useDiscardGuard, useReportUnsavedEdits } from '../hooks/useUnsavedEdits';
import type { ChildFilterPlan } from '../lib/form-subform';

const EMPTY_VALUES: Record<string, unknown> = {};

/** Unqualified suffix of a possibly "schema.name"-qualified identifier. */
function unqualified(id: string): string {
  const dot = id.lastIndexOf('.');
  return dot >= 0 ? id.slice(dot + 1) : id;
}

/**
 * Resolves the definition's bound table against the introspected schema. The
 * builder may store a qualified "schema.name" while the schema keys on the
 * GraphQL name, so match on either form. Returns undefined when the table is no
 * longer in the published schema.
 */
export function resolveDefinitionTable(schema: SchemaContextValue, tableId: string): Table | undefined {
  const direct = schema.findTable(tableId);
  if (direct) return direct;
  const unq = unqualified(tableId);
  return schema.data.find(
    (t) => t.graphQlName === tableId || t.dbName === tableId || t.graphQlName === unq || t.dbName === unq,
  );
}

/**
 * Binds a saved definition to the schema's field names. The desktop form builder
 * saves DATABASE column names (`OrderId`, from the bridge's builder schema), while
 * the runner reads and writes GraphQL field names (`orderId`); on a database whose
 * names differ (any PascalCase SQL Server schema) no field matched and the runner
 * showed "no fields". A field, a subform's parent/child columns and a widget hint
 * may name a column either way; each is rewritten to the column's GraphQL name.
 * A name the table does not have is kept, so it is dropped downstream as before.
 * Exported for tests.
 */
export function bindDefinitionToSchema(
  definition: FormDefinition,
  table: Table,
  schema?: SchemaContextValue,
  fieldMetadata?: Record<string, FieldWidgetHint>,
): { definition: FormDefinition; fieldMetadata?: Record<string, FieldWidgetHint> } {
  const nameIn = (t: Table, id: string) =>
    t.columns.find((c) => c.name === id)?.name ?? t.columns.find((c) => c.dbName === id)?.name ?? id;
  const subforms = definition.subforms?.map((sub) => {
    const child = schema ? resolveDefinitionTable(schema, sub.childTable) : undefined;
    return {
      ...sub,
      parentColumns: sub.parentColumns.map((c) => nameIn(table, c)),
      childColumns: child ? sub.childColumns.map((c) => nameIn(child, c)) : sub.childColumns,
    };
  });
  return {
    definition: {
      ...definition,
      fields: definition.fields.map((f) => ({ ...f, column: nameIn(table, f.column) })),
      ...(subforms ? { subforms } : {}),
    },
    fieldMetadata: fieldMetadata
      ? Object.fromEntries(Object.entries(fieldMetadata).map(([k, v]) => [nameIn(table, k), v]))
      : undefined,
  };
}

/** A definition field paired with its resolved schema column and effective widget. */
interface BoundField {
  field: FormField;
  column: Column;
  control: ReturnType<typeof resolveWidget>['control'];
  readOnly: boolean;
  /**
   * The single-column foreign key this field holds, with the linked table's
   * column it points at. The field shows the linked row's label, as the grid's
   * FK cell does. A composite FK member stays a plain input (its tuple has no
   * one column to pick by).
   */
  fk?: { join: Join; destinationColumn: string } | undefined;
}

/** The single-column foreign key `column` is the source of, if any. */
function singleFkOf(table: Table, column: Column): BoundField['fk'] {
  const join = (table.singleJoins ?? []).find((j) => !isComposite(j) && isFkMember(j, column.name));
  if (!join) return undefined;
  const destinationColumn = fkDestinationColumnFor(join, column.name);
  return destinationColumn ? { join, destinationColumn } : undefined;
}

/**
 * Draft-seeding key for new-record mode. Not a valid rowIdOf output (which is
 * either an encoded key or `row-<index>`), so it can never collide with a real row.
 */
const NEW_ROW_KEY = '\u0000new';

/**
 * Whether the draft holds an edit: a field whose value differs from the one it
 * was seeded with. Inputs hand back text, so `5` and `"5"` (and an empty input
 * over a null) are the same value.
 */
export function draftDiffers(draft: Record<string, unknown>, baseline: Record<string, unknown>): boolean {
  const text = (v: unknown) => (v !== null && typeof v === 'object' ? JSON.stringify(v) : String(v ?? ''));
  for (const key of new Set([...Object.keys(draft), ...Object.keys(baseline)])) {
    if (draft[key] !== baseline[key] && text(draft[key]) !== text(baseline[key])) return true;
  }
  return false;
}

/** Where the runner is currently pointed: an absolute row offset, or a pinned PK route. */
type Location = { kind: 'offset'; index: number } | { kind: 'pk'; route: string };

interface BrowseResponse {
  [table: string]: { total: number; data: Record<string, unknown>[] };
}
interface SingleRowResponse {
  value: { data: Record<string, unknown>[] };
}

/** Selection field list for a row read: every displayed column plus all PK columns. */
function selectFields(bound: BoundField[], table: Table): string[] {
  const names = new Set<string>();
  for (const b of bound) names.add(b.column.name);
  for (const pk of table.primaryKeys ?? []) names.add(pk);
  return [...names];
}

/**
 * The paged browse query: one row at an absolute offset, plus the total count.
 * A scope (a subform's parent filter) restricts both the row and the total, so
 * browsing never leaves the parent's child rows.
 */
function buildBrowseQuery(table: Table, fields: readonly string[], scope: ChildFilterPlan | undefined): string {
  assertGraphQlName(table.name, 'form browse table name');
  for (const f of fields) assertGraphQlName(f, 'form browse selection field');
  const params = ['$limit: Int', '$offset: Int', ...(scope?.params ?? [])].join(', ');
  const filter = scope ? ` filter: ${scope.filter}` : '';
  return `query FormBrowse_${table.name}(${params}) { ${table.name}(limit: $limit offset: $offset${filter}) { total data { ${fields.join(' ')} } } }`;
}

/** Coerces a stored value into what the control's input element expects. */
function toInputValue(control: BoundField['control'], column: Column, raw: unknown): string | boolean {
  if (control === 'checkbox') return !!raw;
  if ((control === 'date' || control === 'datetime') && (raw == null || typeof raw === 'string')) {
    return toDateInputValue(raw ?? undefined, control === 'datetime' || (isDateColumn(column) && false));
  }
  return raw == null ? '' : String(raw);
}

interface ServerErrorMap {
  fields: Record<string, string>;
  form: string | null;
}

/**
 * Splits a mutation error into per-field messages (when the GraphQL error path
 * ends at a displayed column) and a form-level remainder. A transport that drops
 * the error path (binary/joined-message) falls back to a single form-level
 * message — best-effort, never swallowed.
 */
function mapServerError(error: unknown, columnNames: Set<string>): ServerErrorMap {
  const out: ServerErrorMap = { fields: {}, form: null };
  const errs = (error as { errors?: { message: string; path?: (string | number)[] }[] })?.errors;
  if (Array.isArray(errs)) {
    const formParts: { message: string }[] = [];
    for (const e of errs) {
      const leaf = e.path?.[e.path.length - 1];
      if (typeof leaf === 'string' && columnNames.has(leaf)) out.fields[leaf] = e.message;
      else formParts.push(e);
    }
    out.form = formParts.length > 0 ? validationMessage(formParts) : null;
    return out;
  }
  out.form = error instanceof Error ? error.message : String(error);
  return out;
}

interface FormRunnerViewProps {
  table: Table;
  definition: FormDefinition;
  /** App-metadata widget hints keyed by column name (widget / visible / readOnly). */
  fieldMetadata?: Record<string, FieldWidgetHint>;
  onClose?: () => void;
  schema?: SchemaContextValue;
  /** Values fixed by a containing form when creating a related record. */
  initialValues?: Record<string, unknown>;
  /** Fields supplied by a containing form; retain them in mutations but do not render inputs. */
  hiddenFields?: readonly string[];
  /** Opens the runner directly in create mode for a related-record action. */
  startInNewMode?: boolean;
  /** Opens the runner on this row for a related-record edit action. */
  initialPkRoute?: string;
  /** Restricts record browsing to these rows (a subform's parent filter). */
  scope?: ChildFilterPlan;
}

/**
 * The bound runtime for a resolved table. Split from {@link FormRunner} so it can
 * be exercised directly with a `Table` and a fetcher, without a schema fetch.
 */
export function FormRunnerView({ table, definition: savedDefinition, fieldMetadata: savedMetadata, onClose, schema, initialValues = EMPTY_VALUES, hiddenFields = [], startInNewMode = false, initialPkRoute, scope }: FormRunnerViewProps) {
  // The record toolbar is one Tab stop with arrows along it (APG toolbar), as
  // its role promises; each of its ten controls was a Tab stop.
  const { ref: toolbarRef, toolbarProps } = useRovingToolbar<HTMLDivElement>();
  const { definition, fieldMetadata } = useMemo(
    () => bindDefinitionToSchema(savedDefinition, table, schema, savedMetadata),
    [savedDefinition, table, schema, savedMetadata],
  );
  const fetcher = useFetcher();
  const editorKey = useEditorQueryKey();
  const cacheScope = useEditorCacheScope();
  const queryClient = useQueryClient();

  const columnByName = useMemo(
    () => new Map(table.columns.map((c) => [c.name, c] as const)),
    [table],
  );

  // Displayed fields: included + visible + still present in the schema.
  const [location, setLocation] = useState<Location>(initialPkRoute ? { kind: 'pk', route: initialPkRoute } : { kind: 'offset', index: 0 });
  const [mode, setMode] = useState<'browse' | 'new'>(startInNewMode ? 'new' : 'browse');
  const [draft, setDraft] = useState<Record<string, unknown>>(initialValues);
  const [fieldErrors, setFieldErrors] = useState<Record<string, string>>({});
  const [formError, setFormError] = useState<string | null>(null);
  // Delete is irreversible: the footer button only opens a confirmation.
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const [jump, setJump] = useState('');
  const [total, setTotal] = useState(0);

  const isNew = mode === 'new';
  // What the caller's login may write here: New, Save and Delete follow it.
  const access = useMemo(() => tableWriteAccess(table), [table]);
  const saveRefusal = isNew ? access.reason.create : access.reason.update;
  const saveReasonId = useId();

  const bound = useMemo<BoundField[]>(() => {
    return visibleFields(definition)
      .map((field): BoundField | null => {
        const column = columnByName.get(field.column);
        if (!column) return null;
        const w = resolveWidget(field, fieldMetadata?.[field.column]);
        if (!w.visible) return null;
        const fk = singleFkOf(table, column);
        const control = w.control === 'select' && !fk && !column.enumValues?.length ? plainControl(column) : w.control;
        return { field, column, control, readOnly: w.readOnly, fk };
      })
      .filter((b): b is BoundField => b !== null);
  }, [definition, columnByName, fieldMetadata, table]);

  // Whether a field is editable in the current mode. Identity/computed columns
  // are never editable; a PK is locked while browsing (its value is the WHERE
  // key) but editable when creating a client-supplied (e.g. composite) key. The
  // row's version is locked the same way: an update sends the one it was read with.
  const isEditable = useCallback(
    (b: BoundField): boolean => {
      if (b.readOnly || b.column.isReadOnly || b.column.isIdentity) return false;
      if ((b.column.isPrimaryKey || b.column.isConcurrencyToken) && !isNew) return false;
      return true;
    },
    [isNew],
  );

  const editColumns = useMemo(
    () => bound.filter(isEditable).map((b) => ({ column: b.column })),
    [bound, isEditable],
  );
  const idColumns = useMemo(() => pkColumnsOf(table), [table]);
  const editColumnNames = useMemo(
    () => new Set(editColumns.map((e) => e.column.name)),
    [editColumns],
  );

  const fields = useMemo(() => {
    const selected = new Set([...selectFields(bound, table), ...tokenSelection(table)]);
    for (const subform of definition.subforms ?? []) for (const source of subform.parentColumns) selected.add(source);
    return [...selected];
  }, [bound, table, definition.subforms]);

  // The active-row read: an offset browse (row + total) or a pinned by-PK lookup.
  const rowQuery = useMemo(() => {
    if (isNew || bound.length === 0) return null;
    if (location.kind === 'offset') {
      return { text: buildBrowseQuery(table, fields, scope), variables: { ...scope?.variables, limit: 1, offset: location.index }, kind: 'offset' as const };
    }
    const pkFilter = parsePkRoute(location.route, table);
    const pkEq = pkFilter ? buildPkEqFilter(pkFilter, table) : null;
    if (!pkEq) return null;
    return { text: buildSingleRowQuery(table, pkEq, fields), variables: pkEq.variables, kind: 'pk' as const };
  }, [isNew, bound.length, location, table, fields, scope]);

  const { data: rowData, isLoading, error: rowError } = useQuery({
    queryKey: editorKey('formRunner', rowQuery?.text, rowQuery?.variables),
    queryFn: () => fetcher.query<BrowseResponse | SingleRowResponse>(rowQuery!.text, rowQuery!.variables),
    enabled: !isNew && rowQuery !== null,
  });

  // Unwrap the active row + total from whichever read shape came back.
  const readRow = useMemo<Record<string, unknown> | null>(() => {
    if (!rowData || !rowQuery) return null;
    if (rowQuery.kind === 'offset') {
      const page = (rowData as BrowseResponse)[table.name];
      return page?.data?.[0] ?? null;
    }
    return (rowData as SingleRowResponse).value?.data?.[0] ?? null;
  }, [rowData, rowQuery, table.name]);

  // Track the total from offset reads so the position label stays accurate. It
  // is state (not derived) because a by-PK read carries no total and the label
  // keeps the last known one; adjusted during render so it never lags a paint.
  const offsetTotal = rowData && rowQuery?.kind === 'offset'
    ? (rowData as BrowseResponse)[table.name]?.total
    : undefined;
  if (offsetTotal !== undefined && offsetTotal !== total) setTotal(offsetTotal);

  // The values the draft was seeded with. The draft is dirty only while a value
  // differs from them: typing a field back to what was loaded is not an edit,
  // and must not pin the form against a re-seed (a concurrent writer's change
  // would then be saved over with the old values).
  const [baseline, setBaseline] = useState<Record<string, unknown>>({});
  // The row the baseline was read from: an update sends its version, not the
  // version of a later read the draft was kept over.
  const [baselineRow, setBaselineRow] = useState<Record<string, unknown> | null>(null);
  // The last save was refused because the row changed after it was read.
  const [isStale, setIsStale] = useState(false);
  const hasToken = concurrencyTokenOf(table) !== undefined;
  // What the draft was last seeded from.
  const [seededFrom, setSeededFrom] = useState<{
    rowKey: string | null;
    currentRow: Record<string, unknown> | null;
    location: Location;
    isNew: boolean;
    bound: BoundField[];
    initialValues: Record<string, unknown>;
  } | null>(null);

  // A child form open under this record holds values of its own.
  const [childDirty, setChildDirty] = useState(false);
  const dirty = childDirty || draftDiffers(draft, baseline);
  useReportUnsavedEdits(dirty);
  const { ask, dialog: discardDialog } = useDiscardGuard(dirty);
  // Counts discards, so the child forms of a discarded move start over.
  const [discards, setDiscards] = useState(0);
  const discard = () => {
    setDraft(baseline);
    setDiscards((n) => n + 1);
  };

  // A re-read can find another record at this offset (a row added before it),
  // or none. Unsaved values stay with the record they were typed on.
  const held = dirty && !isNew && seededFrom?.location === location && seededFrom.currentRow
    && (!readRow || rowIdOf(readRow, table, 0) !== seededFrom.rowKey)
    ? seededFrom.currentRow
    : null;
  const currentRow = held ?? readRow;

  // Identity of the row the draft was seeded from. Re-seeding keys on THIS, not
  // on the `currentRow` OBJECT: a background refetch (window focus, or the
  // invalidateQueries fired after any save/delete) mints a new object for the
  // same row whenever a concurrent writer touched any column, and the old
  // object-identity dependency then overwrote whatever the user had typed.
  // Same guard shape as the dirty check in data-edit.tsx.
  const rowKey = isNew ? NEW_ROW_KEY : currentRow ? rowIdOf(currentRow, table, 0) : null;

  // Seed the editable draft whenever the row under the form changes. Done
  // while rendering (comparing against the inputs of the last seed) rather
  // than in an effect, so a new row never paints with the previous draft.
  const seedInputs = { rowKey, currentRow, location, isNew, bound, initialValues };
  if (
    !seededFrom ||
    seededFrom.rowKey !== rowKey ||
    seededFrom.currentRow !== currentRow ||
    seededFrom.isNew !== isNew ||
    seededFrom.bound !== bound ||
    seededFrom.initialValues !== initialValues ||
    // No unsaved values any more over a row read since (a save, a typed-back edit).
    (hasToken && !isNew && baselineRow !== currentRow && !draftDiffers(draft, baseline))
  ) {
    setSeededFrom(seedInputs);
    // Same row, unsaved edits pending: keep them. The guard is scoped to the row
    // it protects — a key change always re-seeds, so navigating away can never
    // leave an abandoned draft sitting over a different record.
    if (!(seededFrom && seededFrom.rowKey === rowKey && draftDiffers(draft, baseline))) {
      setFieldErrors({});
      setFormError(null);
      setIsStale(false);
      setBaselineRow(isNew ? null : currentRow);
      if (isNew) {
        setDraft(initialValues);
        setBaseline(initialValues);
      } else {
        const next: Record<string, unknown> = {};
        for (const b of bound) next[b.column.name] = currentRow?.[b.column.name] ?? null;
        setDraft(next);
        setBaseline(next);
      }
    }
  }

  const currentIndex = location.kind === 'offset' ? location.index : -1;
  // Null while pinned to a key: the offset is unknown, so canNavigate offers
  // only First (see form-runner-nav).
  const navPosition = location.kind === 'offset' ? location.index : null;

  // editId drives the update WHERE clause (route-encoded, composite-safe).
  const editId = useMemo(() => {
    if (isNew || !currentRow) return '';
    return rowIdOf(currentRow, table, currentIndex < 0 ? 0 : currentIndex);
  }, [isNew, currentRow, table, currentIndex]);

  const mutation = useTableMutation(table, editColumns, idColumns, editId);
  const del = useDeleteMutation(table);

  const navigate = useCallback(
    (dir: NavDirection) => {
      setMode('browse');
      setLocation((loc) => {
        if (loc.kind === 'pk' && dir !== 'first') return loc;
        const from = loc.kind === 'offset' ? loc.index : 0;
        return { kind: 'offset', index: nextIndex(from, total, dir) };
      });
    },
    [total],
  );

  const startNew = useCallback(() => {
    setMode('new');
  }, []);

  const doJump = useCallback(() => {
    const route = jump.trim();
    if (route === '') return;
    setMode('browse');
    setLocation({ kind: 'pk', route });
  }, [jump]);

  const setField = useCallback((name: string, value: unknown) => {
    // A date input holds a cut-down form of the stored value: typed back to
    // what it showed, the field holds the stored value again.
    const b = bound.find((f) => f.column.name === name);
    const typedBack = b && (b.control === 'date' || b.control === 'datetime')
      && toInputValue(b.control, b.column, value) === toInputValue(b.control, b.column, baseline[name]);
    setDraft((d) => ({ ...d, [name]: typedBack ? baseline[name] : value }));
  }, [bound, baseline]);

  const save = useCallback(async () => {
    // Client validation mirrors the server rules before any write.
    const errs: Record<string, string> = {};
    for (const b of bound) {
      if (!isEditable(b)) continue;
      // An update sends only what changed, so it judges only that.
      if (!isNew && isUntouched(draft[b.column.name], baseline[b.column.name])) continue;
      const required = b.field.required || isFieldRequired(b.column, isNew);
      const msg = validateFieldValue(b.column, draft[b.column.name], required);
      if (msg) errs[b.column.name] = msg;
    }
    if (Object.keys(errs).length > 0) {
      setFieldErrors(errs);
      setFormError(null);
      return;
    }
    setFieldErrors({});
    setFormError(null);
    setIsStale(false);

    // Only the editable columns travel in the detail; the update path re-derives
    // the PK from editId, and the insert path carries any client-supplied key.
    const detail: Record<string, unknown> = {};
    for (const name of editColumnNames) detail[name] = draft[name];

    try {
      if (isNew) {
        // insert() resolves to the mutation's data payload `{ <table>: <scalar> }`;
        // the scalar is the generated identity for a single identity PK.
        const payload = (await mutation.insert(detail)) as Record<string, unknown> | null;
        const identity = payload?.[table.name];
        // Land on the created row. A single identity PK comes back as that
        // scalar; otherwise (composite / client-supplied) the key values are
        // the ones we just submitted.
        const pk: PkFilter = {};
        const keys = table.primaryKeys ?? [];
        for (const k of keys) {
          const col = columnByName.get(k);
          pk[k] = keys.length === 1 && col?.isIdentity ? identity : draft[k];
        }
        setMode('browse');
        setLocation({ kind: 'pk', route: encodePkRoute(pk, table) });
      } else {
        const changed = changedFields(detail, detail, baseline);
        // Nothing changed: there is nothing to write.
        if (Object.keys(changed).length === 0) return;
        await mutation.update(changed, baselineRow ?? undefined);
        // The draft is now what the server holds, so drop the dirty guard and let
        // the re-read below re-seed — otherwise the guard would pin the form to a
        // stale draft for the rest of the row's visit.
        setBaseline(draft);
        // Re-read so the displayed row reflects what was persisted.
        invalidateAfterTableWrite(queryClient, cacheScope, table.name);
      }
    } catch (e) {
      if (isStaleRowError(e)) {
        setIsStale(true);
        return;
      }
      const mapped = mapServerError(e, editColumnNames);
      setFieldErrors(mapped.fields);
      setFormError(mapped.form);
    }
  }, [bound, isEditable, draft, baseline, baselineRow, editColumnNames, isNew, mutation, table, columnByName, queryClient, cacheScope]);

  const remove = async () => {
    const pk = pkFilterFor(currentRow, table);
    if (!pk) {
      setFormError("This record has no complete key, so it can't be deleted.");
      return;
    }
    try {
      await del.deleteRow(pk);
      // The values typed on the deleted record go with it.
      discard();
      setMode('browse');
      setLocation({ kind: 'offset', index: Math.max(0, (currentIndex < 0 ? 0 : currentIndex) - 1) });
      invalidateAfterTableWrite(queryClient, cacheScope, table.name);
    } catch (e) {
      setFormError(e instanceof Error ? e.message : String(e));
    }
  };

  if (bound.length === 0) {
    return <div className={classes.notice}>This form has no fields that match the current schema.</div>;
  }

  const positionText =
    location.kind === 'pk' ? keyPositionLabel(location.route, table) : positionLabel(currentIndex, total);
  const noRecords = !isNew && location.kind === 'offset' && total === 0 && !isLoading;

  return (
    <div className={classes.root}>
      <div ref={toolbarRef} {...toolbarProps} className={classes.toolbar} role="toolbar" aria-label="Record navigation">
        <button type="button" className={classes.btn} onClick={() => ask(() => navigate('first'), discard)} disabled={isNew || !canNavigate(navPosition, total, 'first')} aria-label="First record">« First</button>
        <button type="button" className={classes.btn} onClick={() => ask(() => navigate('prev'), discard)} disabled={isNew || !canNavigate(navPosition, total, 'prev')} aria-label="Previous record">‹ Previous</button>
        <span className={classes.position} role="status" aria-label="Record position">{isNew ? 'New record' : positionText}</span>
        <button type="button" className={classes.btn} onClick={() => ask(() => navigate('next'), discard)} disabled={isNew || !canNavigate(navPosition, total, 'next')} aria-label="Next record">Next ›</button>
        <button type="button" className={classes.btn} onClick={() => ask(() => navigate('last'), discard)} disabled={isNew || !canNavigate(navPosition, total, 'last')} aria-label="Last record">Last »</button>
        {/* Re-reads the record and its subforms after a change made elsewhere;
            unsaved edits in the draft are kept, with their record. */}
        <button type="button" className={classes.btn} onClick={() => refreshTableData(queryClient, cacheScope, table.name)} disabled={isNew} aria-label="Refresh record" title="Re-read this record and its related records">Refresh</button>
        <span className={classes.spacer} />
        <input
          className={classes.jump}
          value={jump}
          onChange={(e) => setJump(e.target.value)}
          placeholder="Jump to key…"
          aria-label="Jump to key"
        />
        <button type="button" className={classes.btn} onClick={() => { if (jump.trim() !== '') ask(doJump, discard); }} aria-label="Go to key">Go</button>
        {access.canCreate && <button type="button" className={classes.btn} onClick={() => ask(startNew, discard)} aria-label="New record">New</button>}
        {onClose && <button type="button" className={classes.btn} onClick={() => ask(onClose, discard)} aria-label="Close form">Close</button>}
      </div>

      <div className={classes.body}>
        <h2 className={classes.title}>{definition.title}</h2>
        {formError && <div role="alert" className={classes.formError}>{formError}</div>}
        {isStale && (
          <div className="mb-3">
            {/* With the draft back on its baseline, the row just read seeds the form. */}
            <StaleRowNotice onLoad={async () => { await rereadShownRows(queryClient, cacheScope); setDraft(baseline); setIsStale(false); }} />
          </div>
        )}
        {rowError && <div role="alert" className={classes.formError}>Failed to load record: {(rowError as Error).message}</div>}
        {noRecords ? (
          <p className={classes.notice}>No records. Use “New” to create one.</p>
        ) : (
          <div className={classes.grid} style={{ gridTemplateColumns: `repeat(${definition.columns}, minmax(0, 1fr))` }}>
            {bound.filter((b) => !hiddenFields.includes(b.column.name)).map((b) => {
              // Typing over a save whose new version is not here yet, or could not be read, would be refused.
              const editable = isEditable(b) && !(hasToken && (mutation.isPending || (rowError !== null && !dirty)));
              const value = draft[b.column.name];
              const err = fieldErrors[b.column.name];
              const required = b.field.required || isFieldRequired(b.column, isNew);
              // A new record leaves a column the database fills out of the
              // insert until it is given a value, so its DEFAULT applies.
              const dbDefault = isNew && dbSuppliesInsertValue(b.column) && (value === null || value === undefined || value === '');
              return (
                <label key={b.column.name} className={classes.field}>
                  <span className={classes.label}>
                    {b.field.label}
                    {/* A field the reader cannot change (an identity, a saved key)
                        asks nothing of them, so it carries no asterisk (R2-04). */}
                    {required && editable && <span className={classes.req}> *</span>}
                  </span>
                  {renderControl(b, value, editable, required, setField, schema, dbDefault)}
                  {err && <span role="alert" className={classes.fieldError}>{labelFieldMessage(b.column.name, b.field.label, err)}</span>}
                </label>
              );
            })}
          </div>
        )}
        <UnsavedEditsProvider onChange={setChildDirty}>
          {!isNew && currentRow && schema && (definition.subforms ?? []).map((subform) => {
            const child = resolveDefinitionTable(schema, subform.childTable);
            // Keyed by the parent record: an open child form belongs to it.
            return child ? <FormSubformPanel key={`${subform.relationship}\u0000${rowKey}\u0000${discards}`} parent={table} child={child} subform={subform} row={currentRow} /> : <p key={subform.relationship} className={classes.notice}>{subform.label} is not available in this schema.</p>;
          })}
        </UnsavedEditsProvider>
      </div>

      <div className={classes.footer}>
        {saveRefusal && <p id={saveReasonId} className="text-xs text-muted-foreground">{saveRefusal}</p>}
        <button
          type="button"
          className={classes.primaryBtn}
          onClick={saveRefusal ? undefined : save}
          disabled={mutation.isPending || (noRecords && !isNew)}
          aria-disabled={saveRefusal ? true : undefined}
          aria-describedby={saveRefusal ? saveReasonId : undefined}
        >
          {isNew ? 'Create' : 'Save'}
        </button>
        {!isNew && !noRecords && access.canDelete && (
          <button type="button" className={classes.btn} onClick={() => ask(() => setConfirmingDelete(true))} disabled={del.isPending}>Delete</button>
        )}
      </div>
      <ConfirmDialog
        open={confirmingDelete}
        onOpenChange={setConfirmingDelete}
        title={`Delete this row from ${table.label ?? table.name}?`}
        description="This can't be undone."
        confirmLabel="Delete"
        variant="destructive"
        isPending={del.isPending}
        onConfirm={() => { setConfirmingDelete(false); void remove(); }}
      />
      {discardDialog}
    </div>
  );
}

function renderControl(
  b: BoundField,
  value: unknown,
  editable: boolean,
  required: boolean,
  setField: (name: string, value: unknown) => void,
  schema?: SchemaContextValue,
  dbDefault = false,
): React.ReactNode {
  const name = b.column.name;
  const render = controlRender(b.control);
  const common = {
    id: name,
    'aria-label': b.field.label,
    disabled: !editable,
    className: classes.control,
  } as const;

  if (render.kind === 'checkbox') {
    return (
      <input
        {...common}
        type="checkbox"
        // Untouched over a DEFAULT: neither checked nor unchecked, since the
        // database decides. The first click gives it a value.
        ref={(el) => { if (el) el.indeterminate = dbDefault; }}
        title={dbDefault ? 'Database default' : undefined}
        checked={!!toInputValue('checkbox', b.column, value)}
        onChange={(e) => setField(name, e.target.checked)}
      />
    );
  }
  if (render.kind === 'textarea') {
    return (
      <textarea
        {...common}
        rows={3}
        required={required}
        value={String(toInputValue('text', b.column, value))}
        onChange={(e) => setField(name, e.target.value)}
      />
    );
  }
  if (b.fk && schema && !b.column.enumValues?.length) {
    return <FkSelectControl common={common} fk={b.fk} schema={schema} value={value} required={required} onChange={(v) => setField(name, v)} />;
  }
  if (render.kind === 'select') {
    const options = b.column.enumValues ?? [];
    const labels = b.column.enumLabels && b.column.enumLabels.length === options.length ? b.column.enumLabels : options;
    return (
      <select
        {...common}
        value={String(toInputValue('text', b.column, value))}
        onChange={(e) => setField(name, e.target.value === '' ? null : e.target.value)}
      >
        {!required && <option value="">(none)</option>}
        {options.map((opt, i) => (
          <option key={opt} value={opt}>{labels[i] ?? opt}</option>
        ))}
      </select>
    );
  }
  if (isExactScalar(b.column.paramType) && (render.type === 'number' || render.type === 'text')) {
    return <ExactNumberControl common={common} column={b.column} value={value} required={required} onChange={(v) => setField(name, v)} />;
  }
  return (
    <input
      {...common}
      type={render.type}
      required={required}
      placeholder={dbDefault ? 'Database default' : undefined}
      value={String(toInputValue(b.control, b.column, value))}
      onChange={(e) => setField(name, e.target.value)}
    />
  );
}

/**
 * A single-column foreign-key field: a dropdown that names each linked row by
 * its label, through the same reference queries (useTableRef, table-ref.ts's
 * refLabelColumn → row-label.ts) the record dialog uses and the same label
 * column the grid's FK cell shows, so `CustomerId 8` reads `Ashgrove School`.
 * The stored row's label is looked up on its own; the option list loads when
 * the reader focuses the field. A key with no row shows as itself, marked as matching nothing.
 */
function FkSelectControl({ common, fk, schema, value, required, onChange }: {
  common: { id: string; 'aria-label': string; disabled: boolean; className: string };
  fk: NonNullable<BoundField['fk']>;
  schema: SchemaContextValue;
  value: unknown;
  required: boolean;
  onChange: (value: string | null) => void;
}) {
  const [open, setOpen] = useState(false);
  const table = fk.join.destinationTable;
  const options = useTableRef(schema, table, fk.destinationColumn, '', open);
  const empty = value === null || value === undefined || value === '';
  const current = empty ? '' : String(value);
  const inList = !empty && options.data.some((r) => String(r.key) === current);
  const lookup = useTableRefValue(schema, table, fk.destinationColumn, empty || inList ? null : value);
  const labelOf = (r: TableRefValue) => (r.label === null || r.label === undefined || String(r.label) === '' ? String(r.key) : String(r.label));
  const selected = empty
    ? null
    // A key no row has (T-07) reads as the key marked as matching nothing.
    : options.data.find((r) => String(r.key) === current) ?? lookup.value ?? { key: current, label: storedRefText(current, lookup, schema.findTable(table)?.label ?? table, schema.findTable(table)?.columns.find((c) => c.name === fk.destinationColumn)?.paramType) };
  return (
    <select
      {...common}
      required={required}
      value={current}
      onFocus={() => setOpen(true)}
      onChange={(e) => onChange(e.target.value === '' ? null : e.target.value)}
    >
      {(!required || empty) && <option value="">{required ? '' : '(none)'}</option>}
      {selected && !inList && <option value={current}>{labelOf(selected)}</option>}
      {options.data.map((r) => (
        <option key={String(r.key)} value={String(r.key)}>{labelOf(r)}</option>
      ))}
      {options.truncated && <option disabled>{cutListText(options.data.length, false)}</option>}
    </select>
  );
}

/**
 * A `money` / `decimal` / BigInt field. A TEXT input, like the record dialog's:
 * `type="number"` reads the value through a double (the rounding exact types
 * exist to avoid) and refuses grouped text. At rest it shows the grid's text
 * (`575.00`); focused, the stored value, which is what editing starts from.
 */
function ExactNumberControl({ common, column, value, required, onChange }: {
  common: { id: string; 'aria-label': string; disabled: boolean; className: string };
  column: Column;
  value: unknown;
  required: boolean;
  onChange: (value: string) => void;
}) {
  const field = useExactNumberField(value, column);
  return (
    <input
      {...common}
      type="text"
      inputMode={isIntegerScalar(column.paramType) ? 'numeric' : 'decimal'}
      required={required}
      value={field.text}
      onFocus={field.onFocus}
      onBlur={field.onBlur}
      onPointerDown={field.onPointerDown}
      onChange={(e) => onChange(e.target.value)}
    />
  );
}

interface FormRunnerProps {
  definition: FormDefinition;
  fieldMetadata?: Record<string, FieldWidgetHint>;
  onClose?: () => void;
}

/**
 * Top-level form runner: resolves the definition's table from the introspected
 * schema, then hands off to {@link FormRunnerView}. Renders loading / error /
 * not-found states so a stale definition cannot crash the tree.
 */
export function FormRunner({ definition, fieldMetadata, onClose }: FormRunnerProps) {
  const schema = useSchema();
  if (schema.loading) return <div className={classes.notice}>Loading schema…</div>;
  if (schema.error) return <div role="alert" className={classes.notice}>Could not load schema: {schema.error.message}</div>;
  const table = resolveDefinitionTable(schema, definition.table);
  if (!table) {
    return <div className={classes.notice}>Table “{definition.table}” is not in the current schema.</div>;
  }
  return <FormRunnerView table={table} definition={definition} fieldMetadata={fieldMetadata} onClose={onClose} schema={schema} />;
}

// Theme-token classes, so the form follows light/dark mode like the rest of the
// editor. Inline style objects hard-coded light-theme colors, and every inline
// style property costs a CSS parse + serialize in jsdom-based tests.
const classes = {
  root: 'flex flex-col h-full min-h-0',
  toolbar: 'flex flex-wrap items-center gap-1.5 px-3 py-2 border-b border-border',
  position: 'min-w-20 text-center text-[13px] text-muted-foreground',
  spacer: 'flex-1',
  jump: 'w-[120px] px-1.5 py-1 border border-input rounded-md bg-transparent text-[13px]',
  body: 'flex-1 min-h-0 overflow-auto p-4',
  title: 'mb-4 text-lg',
  grid: 'grid gap-3.5 max-w-[720px]',
  field: 'flex flex-col gap-1 min-w-0',
  label: 'text-xs font-semibold text-foreground',
  // Disabled reads as not editable: the identity Id looked like any input (R2-04).
  control: 'px-2 py-1.5 border border-input rounded-md bg-transparent text-[13px] disabled:cursor-not-allowed disabled:bg-muted disabled:text-muted-foreground',
  footer: 'flex gap-2 px-3 py-2 border-t border-border',
  // The shared disabled look (ui/button.tsx): these had none, so a disabled
  // Previous or Save looked as live as an enabled one.
  btn: `px-3 py-1.5 border border-border rounded-md bg-transparent cursor-pointer ${DISABLED_DIM}`,
  primaryBtn: `px-4 py-1.5 border border-primary-fill rounded-md bg-primary-fill text-primary-foreground cursor-pointer ${DISABLED_DIM} ${DISABLED_FILL}`,
  req: 'text-destructive',
  formError: 'mb-3 px-2.5 py-2 border border-destructive/40 rounded-md bg-destructive/10 text-destructive text-[13px]',
  fieldError: 'text-xs text-destructive',
  notice: 'p-6 text-muted-foreground',
} as const;
