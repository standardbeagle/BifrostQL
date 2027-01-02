import { useQuery } from "@tanstack/react-query";
import { ComponentProps, ReactElement, ReactNode, useId, useMemo, useState } from "react";
import { useForm, useStore, AnyFieldApi, ReactFormExtendedApi } from "@tanstack/react-form";
import { useSchema } from "./hooks/useSchema";
import { useParams, useNavigate } from "./lib/router";
import { SchemaContextValue, Table, Column, Join } from "./types/schema";
import { TableRefValue, storedRefText, useTableRef, useTableRefValue } from "./hooks/useTableRef";
import { useCompositeTableRef } from "./hooks/useCompositeTableRef";
import { useFetcher } from "./common/fetcher";
import { useEditorQueryKey } from './lib/query-keys';
import { useTableMutation } from "./hooks/useTableMutation";
import { parsePkRoute, buildPkEqFilter, encodeRouteParts, pkColumnsOf, type PkFilter } from "./lib/row-id";
import { describeRecordKey } from "./lib/record-key";
import { changedFields } from "./lib/mutation-payload";
import { browserLengthBounds, columnTextLength, fieldDisplayMessages, validateFieldValue } from "./lib/field-validation";
import { tableWriteAccess } from "./lib/table-access";
import { isComposite } from "./lib/fk";
import { isDateColumn, isDateTimeColumn, toDateInputValue, preserveUntouchedDateValues } from "./lib/date-input";
import { useReportUnsavedEdits } from "./hooks/useUnsavedEdits";
import { dbSuppliesInsertValue, isFieldRequired, isUntouched, offersExplicitNull, restoreBlankNulls } from "./lib/mutation-payload";
import { matchesLabel } from "./lib/label-match";
import { useFkSearch } from "./hooks/useFkSearch";
import { FkSearchBox, cutListText } from "./components/fk-list-search";
import { unmatchedKeyText } from "./lib/row-label";
import { usableEnumLabels } from "./lib/format-value";
import { useExactNumberField } from "./hooks/useExactNumberField";
import {
    Dialog,
    DialogContent,
    DialogDescription,
    DialogFooter,
    DialogTitle,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Checkbox } from "@/components/ui/checkbox";
import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
    SelectValue,
} from "@/components/ui/select";
import { Label } from "@/components/ui/label";
import { Button } from "@/components/ui/button";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { LoaderCircle, Lock, Save, X, AlertCircle } from "lucide-react";
import { ContentEditor } from "@/components/content-editor";
import { detectContentKind, isBinaryDbType, isLongTextDbType, isJsonColumn } from "@/lib/content-detect";
import { isBooleanScalar, isExactScalar, isIntegerScalar, isNumericScalar } from "@/lib/scalar-types";
import { isPresent } from "@/lib/presence";
import { isStaleRowError, tokenSelection } from "./lib/concurrency-token";
import { StaleRowNotice } from "./components/stale-row-notice";


// Sentinel for the "(none)" option in FK/enum selects. Radix's Select rejects an
// empty-string item value, so we round-trip this and map it back to null on change.
export const NONE_VALUE = "__none__";

/**
 * Maps a form value to the Radix `<Select>` control value. Radix shows the
 * placeholder for '', so a cleared/unset value must map to the "(none)" item's
 * sentinel whenever that item is offered — otherwise clearing a value would be
 * indistinguishable from never having picked one.
 */
export function selectControlValue(value: unknown, offersNone: boolean): string {
    if (value === null || value === undefined || value === '') return offersNone ? NONE_VALUE : '';
    return String(value);
}

/**
 * Radix's Select emits onValueChange('') when the item matching the current
 * value UNMOUNTS — which happens legitimately here whenever an FK select swaps
 * its fallback "raw key" item for the freshly-fetched window item, or the
 * option window reloads. That emission is never a user action (a user picks a
 * real value or the NONE_VALUE sentinel), but handled as one it silently
 * cleared the stored FK to '' and the dialog showed the placeholder over a row
 * that HAS a value — then Save failed "required". Drop it.
 */
export function guardSelectClear(onChange: (val: string) => void): (val: string) => void {
    return (val) => {
        if (val === '') return;
        onChange(val);
    };
}

/**
 * Shared onSubmit/onBlur validators for a form field — client and server enforce
 * identical rules through validateFieldValue, and blur gives per-field feedback
 * before the user hits Save. An update judges only the fields it would send
 * (changedFields); an insert judges them all.
 */
function fieldValidators(column: Column, isRequired: boolean, isInsert: boolean) {
    const validate = ({ value, fieldApi }: { value: unknown; fieldApi: AnyFieldApi }) =>
        !isInsert && isUntouched(value, fieldApi.form.options.defaultValues?.[column.name])
            ? undefined
            : validateFieldValue(column, value, isRequired);
    // As the reader types, a value the column cannot take ("12abc" in a number)
    // reads as an error at once, as the grid's inline edit refuses it (R1-06).
    // An empty field waits for blur or submit, so a required field does not
    // complain while it is being filled in.
    const validateTyped = ({ value }: { value: unknown }) =>
        value === undefined || value === null || value === '' ? undefined : validateFieldValue(column, value, false);
    return { onSubmit: validate, onBlur: validate, onChange: validateTyped };
}

/**
 * The server's refusals tied to fields (`extensions.columns`, read by
 * `@bifrostql/react` into `BifrostGraphQLError.fieldErrors`), one message per
 * field the form shows: a duplicate email or a broken relationship lands under
 * its field, which then reads aria-invalid like a client-side refusal.
 */
export function serverFieldMessages(error: unknown, fields: ReadonlySet<string>): Map<string, string> {
    const messages = new Map<string, string>();
    const fieldErrors = (error as { fieldErrors?: unknown } | null)?.fieldErrors;
    if (!Array.isArray(fieldErrors)) return messages;
    for (const entry of fieldErrors as { field?: unknown; message?: unknown }[]) {
        if (typeof entry?.field !== 'string' || typeof entry.message !== 'string') continue;
        if (fields.has(entry.field) && !messages.has(entry.field)) messages.set(entry.field, entry.message);
    }
    return messages;
}

/** Shared error/aria wiring for a form field's control. */
function fieldA11y(field: AnyFieldApi, errorId: string) {
    const hasError = field.state.meta.errors.length > 0;
    return {
        hasError,
        ariaProps: {
            'aria-invalid': hasError,
            'aria-describedby': hasError ? errorId : undefined,
        },
    };
}

/**
 * Columns edited through the ContentEditor (textarea) rather than a plain input.
 * `text` by name is long text only where the server says it is a large value
 * (`isLargeValue`): SQLite TEXT and PostgreSQL text are the ordinary string
 * type, so Name, Slug and Sku took an 80 px textarea each and a 14-column Add
 * dialog scrolled (R2-02). Such a column still gets the textarea when the value
 * it holds is long or spans lines, which a one-line input would flatten.
 */
export function isContentColumn(c: Column, stored?: unknown): boolean {
    if (isBinaryDbType(c.dbType) || isJsonColumn(c)) return true;
    if (!isLongTextDbType(c.dbType)) return false;
    if (c.isLargeValue !== false) return true;
    return typeof stored === 'string' && detectContentKind(stored, c.dbType) !== 'text';
}

const EMPTY_PK_EQ_FILTER = { filterText: "", variables: {} as Record<string, unknown>, params: [] as string[] };

interface DataEditRouteParams {
    table?: string;
    editId?: string;
    [key: string]: string | undefined;
}

export type FkRole = 'none' | 'anchor-single' | 'anchor-composite' | 'member-composite';

// A column whose value comes from a fixed set — a foreign key or an enum — keeps
// NULL rather than defaulting to '', so re-saving an untouched row cannot turn an
// unset value into a bogus one. `enumValues` arrives from the server as null, not
// undefined, for every non-enum column.
export function isFkOrEnumColumn(column: Column, fkRole: FkRole): boolean {
    return fkRole !== 'none' || (column.enumValues?.length ?? 0) > 0;
}

interface ColumnJoin {
    column: Column;
    join?: Join;
    /**
     * Where this column sits in its FK (if any):
     *   - none: not part of any FK
     *   - anchor-single: only source column of a single-column FK (legacy ParentField)
     *   - anchor-composite: first source column of a composite FK (drives the CompositeParentField)
     *   - member-composite: subsequent composite-FK column (form input is hidden; value driven by anchor)
     */
    fkRole: FkRole;
}

/**
 * The columns a record form writes. A key column the database does not
 * generate is written on insert (a natural or composite key: `Course(Code,
 * Year, Section)`), and never on update, where it is the row's address, not a
 * value: the form shows it read-only instead ({@link KeyFields}). The row's
 * version column is written on insert alone: an update sends the version the
 * row was read with. Exported for its test.
 */
export function formEditColumns(table: Pick<Table, 'columns'>, isInsert: boolean): Column[] {
    return table.columns.filter((c: Column) => !c.isReadOnly && !c.isIdentity && (isInsert || !(c.isPrimaryKey || c.isConcurrencyToken)));
}

/**
 * The record dialog's title: "<table>: <row label>" when the table has a label
 * column of its own, else the key as a person reads it ("Enrollment: Course
 * Code BIO101, Year 2026, Section 2"). The encoded route (`BIO101::2026::2`) is
 * never shown. A single-column key keeps its bare value ("Orders: 7").
 */
export function editDialogTitle(
    table: Pick<Table, 'label' | 'labelColumn' | 'primaryKeys' | 'columns'>,
    row: Record<string, unknown> | undefined,
    pk: PkFilter | null,
    editId: string,
): string {
    const keys = table.primaryKeys ?? [];
    const labelColumn = table.labelColumn;
    const own = row?.[labelColumn];
    if (labelColumn && !keys.includes(labelColumn) && own !== null && own !== undefined && own !== '') {
        return `${table.label}: ${String(own)}`;
    }
    if (pk && keys.length > 1) return `${table.label}: ${describeRecordKey(table, pk)}`;
    if (pk && keys.length === 1) return `${table.label}: ${String(pk[keys.at(0)!])}`;
    return `${table.label}: ${editId}`;
}

function useTable(schema: SchemaContextValue, tableName: string, isInsert: boolean) {
    return useMemo(() => {
        const table = schema?.data?.find((x: { graphQlName: string | undefined; }) => x.graphQlName === tableName);
        if (!table) throw new Error(`useTable: table '${tableName}' not found in schema`);
        const editColumns = formEditColumns(table, isInsert);
        const editColumnsJoin: ColumnJoin[] = editColumns.map((c: Column) => {
            const anchorJoin = table.singleJoins.find((j: Join) => j.sourceColumnNames[0] === c.graphQlName);
            if (anchorJoin) {
                return {
                    column: c,
                    join: anchorJoin,
                    fkRole: isComposite(anchorJoin) ? ('anchor-composite' as const) : ('anchor-single' as const),
                };
            }
            const memberJoin = table.singleJoins.find((j: Join) => (j.sourceColumnNames ?? []).includes(c.graphQlName));
            if (memberJoin) {
                return { column: c, join: memberJoin, fkRole: 'member-composite' as const };
            }
            return { column: c, fkRole: 'none' as const };
        });
        const idColumns = pkColumnsOf(table);
        return [
            table,
            editColumnsJoin,
            idColumns,
        ] as [Table, ColumnJoin[], Column[]];
    }, [schema, tableName, isInsert]);
}

/** The form's seed for a stored row (`{}` on an insert), with type-correct NULL handling. */
function recordFormValues(value: Record<string, unknown>, editColumns: ColumnJoin[], isInsert: boolean): Record<string, unknown> {
    const values: Record<string, unknown> = {};
    for (const { column: c, fkRole } of editColumns) {
        const isFkOrEnum = isFkOrEnumColumn(c, fkRole);
        if (isInsert && dbSuppliesInsertValue(c)) {
            // Untouched, the insert leaves the column out and its DEFAULT
            // applies; the field shows "Database default" until edited.
            values[c.name] = null;
        } else if (isDateColumn(c)) {
            values[c.name] = toDateInputValue(value[c.name] as string | undefined, isDateTimeColumn(c));
        } else if (isBooleanScalar(c.paramType)) {
            // Preserve NULL for nullable booleans so re-saving an unrelated
            // field doesn't silently coerce an unset boolean to false.
            const raw = value[c.name];
            values[c.name] = c.isNullable && (raw === null || raw === undefined)
                ? null
                : !!raw;
        } else if (isJsonColumn(c)) {
            // JSON columns arrive already parsed (object/array/number/string).
            // Always serialize — including string values — so the editor shows
            // canonical JSON (a stored JSON string "123" reads as "123", not the
            // bare 123), keeping the parse-back on save lossless.
            const raw = value[c.name];
            values[c.name] = raw === undefined || raw === null
                ? ''
                : JSON.stringify(raw, null, 2);
        } else if (isFkOrEnum) {
            // Keep NULL for an unset FK/enum so re-saving an untouched row
            // doesn't turn it into '' (a bogus value / FK violation).
            const raw = value[c.name];
            values[c.name] = raw === null || raw === undefined ? null : raw;
        } else {
            // Nullable text holds NULL as null: its "Set NULL" control and
            // the '' a user clears to are two different values.
            values[c.name] = value[c.name] ?? (offersExplicitNull(c) ? null : '');
        }
    }
    return values;
}

/**
 * Loads the row being edited (by its composite-aware PK route) and derives
 * everything the form needs to bind: the raw stored `value`, the form's
 * `defaultValues` (with type-correct NULL handling for dates, nullable booleans,
 * JSON, and FK/enum columns), and `pkResolveFailed` for a malformed/stale editId.
 */
function useEditRecord(dataTable: Table, editColumns: ColumnJoin[], idColumns: Column[], editId: string) {
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();
    const isInsert = editId === undefined || editId === '';

    const parsedPk = useMemo(
        () => (isInsert ? null : parsePkRoute(editId, dataTable)),
        [isInsert, editId, dataTable],
    );

    const pkEq = useMemo(() => {
        if (isInsert || !parsedPk) return EMPTY_PK_EQ_FILTER;
        return buildPkEqFilter(parsedPk, dataTable) ?? EMPTY_PK_EQ_FILTER;
    }, [isInsert, parsedPk, dataTable]);

    // A malformed or stale editId (bad composite arity, a PK-less table, an empty
    // segment) yields no filter. Rather than render a blank editable form backed by a
    // disabled query — which on save fires a keyless UPDATE against the whole table —
    // treat it as an unresolvable row and show an error state below.
    const pkResolveFailed = !isInsert && pkEq.filterText === "";

    const queryStr = useMemo(() => {
        const paramDecls = pkEq.params.length > 0 ? pkEq.params.join(", ") : "";
        // The key columns too: the form shows them read-only, and the title
        // names the row by them when the table has no label column.
        const fields = [...idColumns.map((c) => c.name), ...editColumns.map(({ column: c }) => c.name), ...tokenSelection(dataTable)];
        return `query GetSingleEdit_${dataTable.name}(${paramDecls}){
            value: ${dataTable.name}(filter: ${pkEq.filterText || "{}"}) {
                data { ${[...new Set(fields)].join(" ")} }
            }
        }`;
    }, [dataTable, editColumns, idColumns, pkEq]);

    const { isLoading, error, data } = useQuery({
        // The projected columns are part of the key: a cached row read with a
        // different projection would seed the form without these fields.
        queryKey: editorKey('editRecord', queryStr, pkEq.variables),
        queryFn: () => fetcher.query<{ value: { data: Record<string, unknown>[] } }>(queryStr, pkEq.variables),
        enabled: !!dataTable && !isInsert && pkEq.filterText !== "",
        // Dropped when the dialog closes, so reopening a row always reads it
        // again: a cached copy (5-minute staleTime) would seed the form with
        // values another client has since changed, and Save sends every field.
        gcTime: 0,
    });

    // `data` is undefined while the query is in flight and defined once it settles,
    // so "the row is missing" is only knowable AFTER it settles. Collapsing both
    // into `?? {}` made a deleted/out-of-scope row indistinguishable from a loading
    // one: every field fell back to its blank default and Save wrote those blanks
    // over the real row. Keep the row undefined and report notFound separately.
    //
    // The form keeps the row it opened on. A later read of it in the background
    // (another window's write, a refocus) would hand a save the newer version
    // with the older values the user is looking at.
    const latest = data?.value?.data?.at(0);
    const recordKey = `${queryStr}\u0000${JSON.stringify(pkEq.variables)}`;
    const [opened, setOpened] = useState<{ recordKey: string; row: Record<string, unknown> } | null>(null);
    if (latest && opened?.recordKey !== recordKey) setOpened({ recordKey, row: latest });
    const row = opened?.recordKey === recordKey ? opened.row : latest;
    const reload = async () => {
        const res = await fetcher.query<{ value: { data: Record<string, unknown>[] } }>(queryStr, pkEq.variables);
        const current = res?.value?.data?.at(0);
        if (!current) throw new Error('the row was deleted, or you can no longer see it.');
        setOpened({ recordKey, row: current });
        return recordFormValues(current, editColumns, isInsert);
    };
    const recordNotFound = !isInsert && data !== undefined && row === undefined;
    const value = useMemo(() => row ?? {}, [row]);

    const defaultValues = useMemo(() => recordFormValues(value, editColumns, isInsert), [value, editColumns, isInsert]);

    return { isLoading, error: row ? null : error, value, defaultValues, pkResolveFailed, recordNotFound, parsedPk, reload };
}

function DataEditDetail({ table, schema, editId, onClose }: { table: string, schema: SchemaContextValue, editId: string, onClose: () => void }) {
    const isInsert = editId === undefined || editId === '';
    const [dataTable, editColumns, idColumns] = useTable(schema, table, isInsert);
    const label = dataTable.label;

    const mutation = useTableMutation(dataTable, editColumns, idColumns, editId);
    // The write this dialog makes, and whether the caller's login may make it. The
    // form still opens (a read-only login can read the row), but Save says why it
    // does nothing instead of failing on the server.
    const access = useMemo(() => tableWriteAccess(dataTable), [dataTable]);
    const saveRefusal = isInsert ? access.reason.create : access.reason.update;
    const saveReasonId = useId();

    const { isLoading, error, value, defaultValues, pkResolveFailed, recordNotFound, parsedPk, reload } = useEditRecord(dataTable, editColumns, idColumns, editId);

    // The last save was refused because the row changed after this form read it.
    const [isStale, setIsStale] = useState(false);

    const form = useForm({
        defaultValues,
        onSubmit: async ({ value: formValues }) => {
            // Enter in a field submits too: a refused write never leaves the client.
            if (saveRefusal) return;
            // Date inputs hold a lossy projection of the stored value (timezone
            // offset and fractional seconds trimmed). For date fields the user
            // did not edit, send the original raw value so saving an unrelated
            // field cannot shift the stored instant.
            // NULLs the form showed as '' go back as null, never as ''.
            const columns = editColumns.map(({ column: c }) => c);
            const restored = restoreBlankNulls(preserveUntouchedDateValues(formValues, value, columns), value, columns);
            // An update sends only the fields the user changed (the server's
            // Update_<t> takes a sparse row; the key comes from the route). Sent
            // whole, a value the form cannot show exactly was written back over
            // the row on an unrelated edit: a Postgres jsonb 'null' came back as
            // NULL, seeded the field empty and was saved as SQL NULL (H-34).
            const detail = isInsert ? restored : changedFields(restored, formValues, defaultValues);
            // Nothing changed: there is nothing to write.
            if (!isInsert && Object.keys(detail).length === 0) {
                onClose();
                return;
            }
            setIsStale(false);
            try {
                await (isInsert ? mutation.insert(detail) : mutation.update(detail, value));
            } catch (error) {
                setIsStale(isStaleRowError(error));
                // Shown under its field as the field's own error (the server
                // slot, so the next client validation does not wipe it), and
                // still in the banner via mutation.error.
                const fields = new Set(columns.map((c) => c.name));
                for (const [field, message] of serverFieldMessages(error, fields)) {
                    form.setFieldMeta(field, (meta) => ({ ...meta, errorMap: { ...meta.errorMap, onServer: message } }));
                }
                throw error;
            }
            onClose();
        },
        listeners: {
            // A server refusal, the refusal Create/Save gave, and the one the
            // last blur gave are about the value they judged: editing the field
            // clears them, and the onChange validator judges the new value. The
            // blur's "Label is required." (Create took focus from the empty
            // field) stayed under a field the user had since filled, until the
            // next blur or submit (H-33).
            onChange: ({ fieldApi }) => {
                const { onServer, onSubmit, onBlur } = fieldApi.state.meta.errorMap;
                if (onServer === undefined && onSubmit === undefined && onBlur === undefined) return;
                fieldApi.setMeta((meta) => ({
                    ...meta,
                    errorMap: { ...meta.errorMap, onServer: undefined, onSubmit: undefined, onBlur: undefined },
                }));
            },
        },
    });

    // Guard against silently dropping unsaved edits: closing a dirty form
    // (Escape, overlay click, header X, Cancel) prompts for confirmation first.
    // isDirty stays true after an edit is put back, so a form whose values all
    // equal the loaded record closes without asking.
    const isDirty = useStore(form.store, (s: { isDirty: boolean; isDefaultValue: boolean }) => s.isDirty && !s.isDefaultValue);
    // A host's move (its Back button) drops the form without asking it.
    useReportUnsavedEdits(isDirty);
    const [confirmDiscard, setConfirmDiscard] = useState(false);
    const requestClose = () => {
        if (isDirty) setConfirmDiscard(true);
        else onClose();
    };

    // Show the dialog shell with a spinner while the record loads, instead of
    // rendering nothing (which left the Edit click with no feedback).
    if (isLoading && !isInsert) {
        return (
            <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
                <DialogContent showCloseButton={false} className="sm:max-w-2xl">
                    <DialogTitle className="sr-only">Loading record</DialogTitle>
                    <DialogDescription className="sr-only">Loading record for editing</DialogDescription>
                    <div className="flex items-center justify-center gap-2 py-10 text-sm text-muted-foreground">
                        <LoaderCircle className="size-4 animate-spin" />
                        Loading…
                    </div>
                </DialogContent>
            </Dialog>
        );
    }
    // Inside the dialog, so a failed load reads as this dialog's error rather
    // than an empty modal over a stray line of page text.
    if (error) {
        return (
            <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
                <DialogContent showCloseButton={false} className="sm:max-w-md">
                    <DialogTitle className="text-sm font-semibold">Cannot load record</DialogTitle>
                    <DialogDescription role="alert" className="text-sm text-destructive">{(error as Error).message}</DialogDescription>
                    <DialogFooter>
                        <Button variant="outline" onClick={onClose}>Close</Button>
                    </DialogFooter>
                </DialogContent>
            </Dialog>
        );
    }

    // Refuse to render an editable form when there is no row behind it — either the
    // key doesn't resolve (an UPDATE with no WHERE columns is a full-table write) or
    // the key resolved but the row is gone (an UPDATE built from blank defaults would
    // overwrite whatever is there). Both must be a visible dead end, never a form.
    if (pkResolveFailed || recordNotFound) {
        return (
            <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
                <DialogContent showCloseButton={false} className="sm:max-w-md">
                    <DialogTitle className="text-sm font-semibold">Cannot edit record</DialogTitle>
                    <DialogDescription className="text-sm text-muted-foreground">
                        {pkResolveFailed
                            ? `This record can't be opened for editing: its key (${editId || 'empty'}) is missing or malformed for the ${label} table.`
                            : `No row in ${label} matches the key ${editId}. It may have been deleted or is no longer visible to you.`}
                        {' '}Return to the grid and try again.
                    </DialogDescription>
                    <div className="flex justify-end">
                        <Button type="button" size="sm" onClick={onClose}>Close</Button>
                    </div>
                </DialogContent>
            </Dialog>
        );
    }

    const title = isInsert ? `New row in ${label}` : editDialogTitle(dataTable, value, parsedPk, editId);

    // One grid in the table's column order: a long-text/content field spans both
    // columns and a boolean takes a cell like any other field. Grouping by kind
    // put Price, Stock, Is Active and Category before Name (a SQLite TEXT column
    // is a content field), so the form read in an order no one designed (R1-15).
    const fieldKind = (c: Column) => isBooleanScalar(c.paramType) ? 'boolean' as const : isContentColumn(c, value?.[c.name]) ? 'content' as const : 'standard' as const;

    return (
        <Dialog open onOpenChange={(open) => { if (!open) requestClose(); }}>
            <DialogContent
                showCloseButton={false}
                className="sm:max-w-2xl max-h-[90vh] flex flex-col gap-0 p-0 overflow-hidden"
            >
                {/* Header */}
                <div className="flex items-center justify-between px-5 py-3 border-b border-border bg-muted/30 shrink-0">
                    <div className="min-w-0">
                        <DialogTitle className="text-sm font-semibold truncate">
                            {title}
                        </DialogTitle>
                        <DialogDescription className="sr-only">
                            {isInsert ? `Create a row in ${label}` : `Edit a row in ${label}`}
                        </DialogDescription>
                    </div>
                    <Button
                        type="button"
                        variant="ghost"
                        size="icon-sm"
                        onClick={requestClose}
                        aria-label="Close"
                        className="shrink-0 -mr-1"
                    >
                        <X className="size-4" />
                    </Button>
                </div>

                {/* Error banner */}
                {/* role=alert: a refused save (a constraint, a duplicate key) is
                    announced, not just painted; the full reason wraps instead of
                    being truncated. UI-061. */}
                {isStale && (
                    <div className="px-5 py-2 border-b border-border shrink-0">
                        <StaleRowNotice onLoad={async () => { form.reset(await reload()); setIsStale(false); }} />
                    </div>
                )}
                {mutation.error && !isStaleRowError(mutation.error) && (
                    <div role="alert" className="flex items-start gap-2 px-5 py-2 bg-destructive/10 border-b border-destructive/20 text-destructive text-sm shrink-0">
                        <AlertCircle className="size-3.5 shrink-0 mt-0.5" aria-hidden="true" />
                        <span className="min-w-0 break-words">{mutation.error.message}</span>
                    </div>
                )}

                {/* Scrollable form body */}
                {/* noValidate: the field validators (validateFieldValue, the same
                    rules the server enforces) report under each field on submit,
                    as Edit does; the browser's own "Please fill out this field"
                    bubble cut in first on Add and named one field at a time (R1-15). */}
                <form
                    noValidate
                    onSubmit={(e) => {
                        e.preventDefault();
                        e.stopPropagation();
                        // handleSubmit rejects when onSubmit's mutate call rejects.
                        // The reason is already rendered from mutation.error above,
                        // but leaving the promise unhandled raises an
                        // unhandledrejection that can trip a global error handler
                        // and hide the real, already-visible message.
                        const formEl = e.currentTarget;
                        form.handleSubmit()
                            .then(() => {
                                // A refused submit puts focus on the first field it
                                // names, as the browser's own validation did (after
                                // the render that marks the fields invalid).
                                if (!form.state.isValid) requestAnimationFrame(() => formEl.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus());
                            })
                            .catch(() => { /* surfaced via mutation.error */ });
                    }}
                    className="flex flex-col flex-1 min-h-0"
                >
                    <div className="flex-1 overflow-y-auto px-5 py-4">
                        <div className="grid grid-cols-1 sm:grid-cols-2 gap-x-4 gap-y-3">
                            {!isInsert && <KeyFields columns={idColumns} row={value} />}
                            {editColumns.map(({ column: ec, join, fkRole }: ColumnJoin) => {
                                const kind = fieldKind(ec);
                                if (kind === 'boolean') return <div key={ec.name} className="self-end"><BooleanField column={ec} form={form} isInsert={isInsert} /></div>;
                                if (kind === 'content') return <div key={ec.name} className="sm:col-span-2"><ContentField column={ec} form={form} isInsert={isInsert} /></div>;
                                return (
                                    <EditField
                                        key={ec.name}
                                        column={ec}
                                        join={join}
                                        fkRole={fkRole}
                                        form={form}
                                        schema={schema}
                                        isInsert={isInsert}
                                    />
                                );
                            })}
                        </div>
                    </div>

                    {/* Footer */}
                    <div className="flex items-center justify-end gap-2 px-5 py-3 border-t border-border bg-muted/30 shrink-0">
                        {saveRefusal && (
                            <p id={saveReasonId} className="mr-auto flex items-center gap-1 text-xs text-muted-foreground">
                                <Lock className="size-3" aria-hidden="true" />
                                {saveRefusal}
                            </p>
                        )}
                        <Button type="button" variant="outline" size="sm" onClick={requestClose}>
                            Cancel
                        </Button>
                        <Button
                            type="submit"
                            size="sm"
                            disabled={mutation.isPending}
                            // aria-disabled, not disabled: Save stays focusable and reads its reason.
                            aria-disabled={saveRefusal ? true : undefined}
                            aria-describedby={saveRefusal ? saveReasonId : undefined}
                            onClick={saveRefusal ? (e) => e.preventDefault() : undefined}
                        >
                            {mutation.isPending ? (
                                <LoaderCircle className="size-3.5 animate-spin" />
                            ) : (
                                <Save className="size-3.5" />
                            )}
                            {isInsert ? 'Create' : 'Save'}
                        </Button>
                    </div>
                </form>
            </DialogContent>
            <ConfirmDialog
                open={confirmDiscard}
                onOpenChange={setConfirmDiscard}
                title="Discard unsaved changes?"
                description={<p>You have unsaved changes. Closing now will discard them.</p>}
                confirmLabel="Discard"
                cancelLabel="Keep editing"
                variant="destructive"
                onConfirm={() => { setConfirmDiscard(false); onClose(); }}
            />
        </Dialog>
    );
}

/**
 * DataEdit component - Form interface for creating and editing database records.
 * 
 * Automatically generates form fields from table schema metadata, including
 * validation rules, foreign key dropdowns, and content editors for large fields.
 * 
 * @example
 * ```tsx
 * // Used within the router context
 * <Route path="/:table/edit/:editId" element={<DataEdit />} />
 * ```
 * 
 * @returns React element containing the edit form dialog
 */
export function DataEdit(): ReactElement {
    const { table, editId } = useParams<DataEditRouteParams>();
    const navigate = useNavigate();

    if (!table) return <div>Table missing</div>;

    // Route-driven edit (deep links, header "New"): close returns up the route.
    // This component serves both '/:table/edit/:editId' (edit) and '/:table/edit'
    // (add), which differ by one segment, so the climb has to differ too. A fixed
    // '../..' overshoots the add route by one and dumps the user on the table list
    // instead of the grid they opened the form from. Climbing relatively (rather
    // than jumping to `/${table}`) keeps the drill-down variants — e.g.
    // '/:table/from/:filterTable/:id/edit/:editId' — landing on their own parent.
    const closePath = editId ? '../..' : '..';
    return <DataEditDialog table={table} editId={editId ?? ''} onClose={() => navigate(closePath)} />;
}

/**
 * Prop-driven edit dialog. Use this to edit a record in place — from a grid at
 * any nesting depth — without changing the route, so the surrounding drill
 * context (parent → child → grandchild, side columns) is preserved. `table` is
 * the table's `graphQlName`; `editId` is the encoded PK route ('' to insert).
 */
export function DataEditDialog({ table, editId, onClose }: { table: string; editId: string; onClose: () => void }): ReactElement {
    const schema = useSchema();

    if (!table) return <div>Table missing</div>;
    if (schema.loading) return <div>Loading...</div>;
    if (schema.error) return <div role="alert">Error: {schema.error.message}</div>;
    // A stale drill link or a bad :table route resolves to a table that is not
    // in the schema. Report it here — before mounting DataEditDetail, whose
    // useTable non-null-asserts the lookup and would otherwise throw a
    // TypeError (reading `.columns` of undefined) straight into the error
    // boundary instead of a readable message.
    if (!schema.findTable(table)) {
        return <div className="p-4 text-sm text-destructive">Table not found: {table}</div>;
    }

    return <DataEditDetail table={table} schema={schema} editId={editId} onClose={onClose} />;
}

/**
 * Type-erased form handle for field components that don't care about the
 * specific field-level validator generics — mirrors the library's own
 * `AnyFieldApi` pattern (see `@tanstack/form-core`), applied to the React
 * form object returned by `useForm`. Form values are always keyed by column
 * name (see `defaultValues` in `DataEditDetail`), so `TFormData` is pinned to
 * `Record<string, unknown>` — only the per-validator generics (which every
 * field component here leaves unset) are erased to `any`. Pinning `TFormData`
 * also avoids a TS variance quirk where `any` there breaks contravariant
 * method params (e.g. `pushFieldValue`) and drops `.useStore` from the
 * intersection type.
 */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
type AnyReactFormApi = ReactFormExtendedApi<Record<string, unknown>, any, any, any, any, any, any, any, any, any, any, any>;

/**
 * The row's key on an edit form: each key column with its value, read-only. A
 * key addresses the row (an update cannot change it), but a composite key's
 * values are what tell an Enrollment row apart, so the form shows them instead
 * of leaving the reader with only Grade and Enrolled On (H-28).
 */
function KeyFields({ columns, row }: { columns: Column[]; row: Record<string, unknown> }) {
    return (
        <>
            {columns.map((c) => {
                const id = `key-${c.name}`;
                const raw = row[c.name];
                return (
                    <div key={id} className="grid gap-1" data-testid="key-field">
                        <Label htmlFor={id} className="flex items-center gap-1 text-xs text-muted-foreground">
                            <Lock className="size-3" aria-hidden="true" />
                            {c.label}
                        </Label>
                        <Input
                            id={id}
                            value={raw === null || raw === undefined ? '' : String(raw)}
                            readOnly
                            aria-readonly="true"
                            className="h-8 text-sm bg-muted/40"
                        />
                    </div>
                );
            })}
        </>
    );
}

interface EditFieldProps {
    column: Column;
    join?: Join;
    fkRole?: FkRole;
    form: AnyReactFormApi;
    schema?: SchemaContextValue;
    /** An insert: a column the database fills may stay blank (its DEFAULT applies). */
    isInsert?: boolean;
}

/** Exported for its test. */
export function CharacterCounter({ current, max }: { current: number; max: number }) {
    const remaining = max - current;
    const isNearLimit = remaining <= 10 && remaining > 0;
    const isAtLimit = remaining <= 0;
    
    // The count itself is not live: announcing "12/50" on every keystroke
    // talked over the typing. Only crossing into the last 10 characters, and
    // reaching the limit, is announced. UI-061.
    const announcement = isAtLimit ? 'Character limit reached' : isNearLimit ? `${remaining} characters left` : '';
    return (
        <div className="text-xs text-right mt-0.5">
            <span
                aria-hidden="true"
                className={
                    isAtLimit
                        ? "text-destructive font-medium"
                        : isNearLimit
                            ? "text-amber-800 dark:text-amber-400"
                            : "text-muted-foreground"
                }
            >
                {current}/{max}
            </span>
            <span className="sr-only" aria-live="polite" data-testid="char-counter-status">{announcement}</span>
        </div>
    );
}

function RangeHint({ min, max, step }: { min?: number | string | null; max?: number | string | null; step?: number | null }) {
    let hint = '';
    if (isPresent(min) && isPresent(max)) hint = `Range: ${min} to ${max}`;
    else if (isPresent(min)) hint = `Min: ${min}`;
    else if (isPresent(max)) hint = `Max: ${max}`;
    // No bound, no hint: a null min and max rendered an empty hint line.
    if (!hint) return null;
    if (isPresent(step) && step !== 1) hint += ` (step: ${step})`;

    return (
        // Static text: a live region here announced nothing useful. UI-061.
        <div className="text-xs text-muted-foreground mt-0.5">
            {hint}
        </div>
    );
}

function EditField({ column, join, fkRole, form, schema, isInsert = false }: EditFieldProps) {
    const name = column.name;
    const isRequired = isFieldRequired(column, isInsert);
    const dbDefault = isInsert && dbSuppliesInsertValue(column);

    // Composite-FK member columns are driven by the anchor's CompositeParentField — hide the input.
    if (fkRole === 'member-composite') return null;
    const isDate = isDateColumn(column);
    const isNumeric = isNumericScalar(column.paramType);
    const showCharCounter = column.maxLength && column.maxLength > 0 && !isDate && !isNumeric;

    // Use enum values if available
    if (column.enumValues && column.enumValues.length > 0) {
        return (
            <EnumField
                column={column}
                form={form}
                isRequired={isRequired}
                isInsert={isInsert}
            />
        );
    }

    if (join && schema) {
        if (fkRole === 'anchor-composite') {
            return <CompositeParentField column={column} join={join} form={form} schema={schema} isRequired={isRequired} isInsert={isInsert} />;
        }
        return <ParentField column={column} join={join} form={form} schema={schema} isRequired={isRequired} isInsert={isInsert} />;
    }

    // Determine input type based on schema metadata or paramType. Datetime columns get a
    // datetime-local input so the time-of-day is editable and preserved on save; a bare
    // date column keeps a date input.
    // A bigint/decimal field keeps a TEXT input: `type="number"` lets the browser
    // normalize the value through a double, which is the rounding the exact-value
    // path exists to avoid. inputMode still brings up a numeric keypad.
    const isExact = isExactScalar(column.paramType);
    const inputType = column.inputType
        || (isDate ? (isDateTimeColumn(column) ? "datetime-local" : "date")
            : isExact ? "text"
            : isNumeric ? "number" : "text");
    const inputMode = isExact ? (isIntegerScalar(column.paramType) ? "numeric" : "decimal") : undefined;

    const errorId = `${name}-error`;

    return (
        <form.Field
            name={name}
            validators={fieldValidators(column, isRequired, isInsert)}
            children={(field: AnyFieldApi) => {
                const { ariaProps } = fieldA11y(field, errorId);
                const explicitNull = offersExplicitNull(column);
                return (
                <div className="grid gap-1">
                    <FieldLabelRow column={column} isRequired={isRequired} field={explicitNull ? field : undefined} />
                    <RecordInput
                        column={column}
                        id={name}
                        type={inputType}
                        inputMode={inputMode}
                        value={field.state.value}
                        placeholder={dbDefault && (field.state.value === null || field.state.value === '')
                            ? 'Database default'
                            : explicitNull && field.state.value === null ? 'NULL' : undefined}
                        onChange={(e) => field.handleChange(e.target.value)}
                        onBlur={field.handleBlur}
                        required={isRequired}
                        {...browserLengthBounds(column)}
                        min={column.min ?? undefined}
                        max={column.max ?? undefined}
                        step={column.step ?? undefined}
                        pattern={column.pattern}
                        title={column.patternMessage}
                        {...ariaProps}
                        className="h-8 text-sm"
                    />
                    {showCharCounter && (
                        <CharacterCounter
                            current={columnTextLength(column, String(field.state.value ?? ''))}
                            max={column.maxLength!}
                        />
                    )}
                    {isNumeric && (
                        <RangeHint min={column.min} max={column.max} step={column.step} />
                    )}
                    <FieldErrors column={column} errors={field.state.meta.errors} id={errorId} />
                </div>
                );
            }}
        />
    );
}

/**
 * The dialog's text input. A `money` / `decimal` value shows the grid's text at
 * rest and the stored value while focused (useExactNumberField); any other
 * column shows its value as it is.
 */
function RecordInput({ column, value, onBlur, ...rest }: Omit<ComponentProps<typeof Input>, 'value' | 'onBlur'> & {
    column: Column;
    value: unknown;
    onBlur?: () => void;
}) {
    const field = useExactNumberField(value, column, { onBlur: onBlur ? () => onBlur() : undefined });
    return <Input {...rest} value={field.text} onFocus={field.onFocus} onBlur={field.onBlur} onPointerDown={field.onPointerDown} />;
}

interface EnumFieldProps {
    column: Column;
    form: AnyReactFormApi;
    isRequired: boolean;
    isInsert: boolean;
}

function EnumField({ column, form, isRequired, isInsert }: EnumFieldProps) {
    const name = column.name;
    const enumValues = column.enumValues || [];
    // Same trust rule as grid cells: labels only when they line up 1:1.
    const enumLabels = usableEnumLabels(column) ?? enumValues;

    const errorId = `${name}-error`;

    return (
        <form.Field
            name={name}
            validators={fieldValidators(column, isRequired, isInsert)}
            children={(field: AnyFieldApi) => {
                const { ariaProps } = fieldA11y(field, errorId);
                return (
                <div className="grid gap-1">
                    <Label htmlFor={name} className="text-xs text-muted-foreground">
                        {column.label}
                        {isRequired && <span className="text-destructive ml-0.5">*</span>}
                    </Label>
                    <Select
                        value={selectControlValue(field.state.value, !isRequired)}
                        onValueChange={guardSelectClear((val) => field.handleChange(val === NONE_VALUE ? null : val))}
                    >
                        <SelectTrigger id={name} className="w-full h-8 text-sm" {...ariaProps}>
                            <SelectValue placeholder={`Select ${column.label}`} />
                        </SelectTrigger>
                        <SelectContent>
                            {!isRequired && (
                                <SelectItem value={NONE_VALUE} className="text-muted-foreground">(none)</SelectItem>
                            )}
                            {enumValues.map((value, index) => (
                                <SelectItem key={value} value={value}>
                                    {enumLabels[index] || value}
                                </SelectItem>
                            ))}
                        </SelectContent>
                    </Select>
                    <FieldErrors column={column} errors={field.state.meta.errors} id={errorId} />
                </div>
                );
            }}
        />
    );
}

const BOOL_TRUE = "true";
const BOOL_FALSE = "false";

function BooleanField({ column, form, isInsert = false }: { column: Column; form: AnyReactFormApi; isInsert?: boolean }) {
    const name = column.name;
    const dbDefault = isInsert && dbSuppliesInsertValue(column);

    // Nullable booleans get a tri-state control (Unset / Yes / No) so an unset
    // value stays NULL instead of collapsing to false on the next save. On an
    // insert, a NOT NULL boolean with a DEFAULT gets it too: its unset state is
    // "Database default", left out of the insert so the DEFAULT applies.
    if (column.isNullable || dbDefault) {
        return (
            <form.Field
                name={name}
                children={(field: AnyFieldApi) => {
                    const v = field.state.value;
                    const current = v === null || v === undefined
                        ? NONE_VALUE
                        : v ? BOOL_TRUE : BOOL_FALSE;
                    return (
                        <div className="grid gap-1 min-w-[10rem]">
                            <Label htmlFor={name} className="text-xs text-muted-foreground">{column.label}</Label>
                            <Select
                                value={current}
                                onValueChange={guardSelectClear((val) => field.handleChange(
                                    val === NONE_VALUE ? null : val === BOOL_TRUE,
                                ))}
                            >
                                <SelectTrigger id={name} className="w-full h-8 text-sm">
                                    <SelectValue />
                                </SelectTrigger>
                                <SelectContent>
                                    <SelectItem value={NONE_VALUE} className="text-muted-foreground">
                                        {dbDefault ? '(database default)' : '(unset)'}
                                    </SelectItem>
                                    <SelectItem value={BOOL_TRUE}>Yes</SelectItem>
                                    <SelectItem value={BOOL_FALSE}>No</SelectItem>
                                </SelectContent>
                            </Select>
                        </div>
                    );
                }}
            />
        );
    }

    return (
        <form.Field
            name={name}
            children={(field: AnyFieldApi) => (
                <label htmlFor={name} className="flex items-center gap-2 cursor-pointer select-none">
                    <Checkbox
                        id={name}
                        checked={!!field.state.value}
                        onCheckedChange={(checked) => field.handleChange(!!checked)}
                        onBlur={field.handleBlur}
                    />
                    <span className="text-sm">{column.label}</span>
                </label>
            )}
        />
    );
}

/**
 * A field's label, plus — when `field` is given (nullable text, see
 * offersExplicitNull) — the explicit "Set NULL" control. Clearing the input
 * writes '', a real value; this button is the only way to write NULL, and it is
 * disabled while the field already holds NULL.
 */
function FieldLabelRow({ column, isRequired, field }: { column: Column; isRequired: boolean; field?: AnyFieldApi }) {
    const isNull = field?.state.value === null;
    return (
        <div className="flex items-center justify-between gap-2">
            <Label htmlFor={column.name} className="text-xs text-muted-foreground">
                {column.label}
                {isRequired && <span className="text-destructive ml-0.5">*</span>}
            </Label>
            {field && (
                <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    className="h-5 px-1.5 text-[11px] text-muted-foreground"
                    // The name contains the visible words (WCAG 2.5.3 label in name): a
                    // speech user says what they see, "Set NULL".
                    aria-label={`Set NULL for ${column.label}`}
                    title={isNull ? `${column.label} is NULL` : `Set ${column.label} to NULL`}
                    disabled={isNull}
                    onClick={() => field.handleChange(null)}
                >
                    {isNull ? 'NULL' : 'Set NULL'}
                </Button>
            )}
        </div>
    );
}

function ContentField({ column, form, isInsert = false }: { column: Column; form: AnyReactFormApi; isInsert?: boolean }) {
    const name = column.name;
    const isRequired = isFieldRequired(column, isInsert);
    const errorId = `${name}-error`;
    return (
        <form.Field
            name={name}
            validators={fieldValidators(column, isRequired, isInsert)}
            children={(field: AnyFieldApi) => {
                const { hasError } = fieldA11y(field, errorId);
                return (
                <div className="grid gap-1">
                    <FieldLabelRow column={column} isRequired={isRequired} field={offersExplicitNull(column) ? field : undefined} />
                    <ContentEditor
                        name={name}
                        label={column.label}
                        value={String(field.state.value ?? '')}
                        dbType={column.dbType}
                        onChange={(val) => field.handleChange(val)}
                        onBlur={field.handleBlur}
                        required={isRequired}
                        invalid={hasError}
                    />
                    <FieldErrors column={column} errors={field.state.meta.errors} id={errorId} />
                </div>
                );
            }}
        />
    );
}

interface FkSelectShellProps {
    field: AnyFieldApi;
    column: Column;
    isRequired: boolean;
    errorId: string;
    /** Controlled Select value — the FK key (ParentField) or composite route (CompositeParentField). */
    value: string;
    onValueChange: (val: string) => void;
    search: string;
    setSearch: (search: string) => void;
    onOpenChange: (open: boolean) => void;
    /** Truthy when the option-list fetch failed — surfaced so an empty dropdown isn't mistaken for "no rows". */
    loadError: unknown;
    /** When set, renders the composite-FK badge and spans both grid columns. */
    composite?: { cols: number };
    /** Said under the list when it does not hold every parent row. */
    cutNote?: string | null;
    /** The `<SelectItem>` option list (differs per FK kind). */
    children: ReactNode;
}

/**
 * Shared dropdown scaffold for single and composite FK fields: label (+ optional
 * composite badge), a searchable `<Select>`, the load-error message, and field
 * errors. The item list is supplied as `children`.
 */
function FkSelectShell({
    field,
    column,
    isRequired,
    errorId,
    value,
    onValueChange,
    search,
    setSearch,
    onOpenChange,
    loadError,
    composite,
    cutNote,
    children,
}: FkSelectShellProps) {
    const { ariaProps } = fieldA11y(field, errorId);
    return (
        <div className={composite ? "grid gap-1 sm:col-span-2" : "grid gap-1"}>
            <Label htmlFor={column.name} className="text-xs text-muted-foreground">
                {column.label}
                {isRequired && <span className="text-destructive ml-0.5">*</span>}
                {composite && (
                    <span className="ml-2 px-1 rounded bg-primary/10 text-[10px] font-medium text-primary">
                        composite FK ({composite.cols} cols)
                    </span>
                )}
            </Label>
            <Select value={value} onValueChange={guardSelectClear(onValueChange)} onOpenChange={onOpenChange}>
                <SelectTrigger id={column.name} className="w-full h-8 text-sm" {...ariaProps}>
                    <SelectValue placeholder={`Select ${column.label}`} />
                </SelectTrigger>
                <SelectContent>
                    <FkSearchBox label={column.label} value={search} onChange={setSearch} />
                    {children}
                    {cutNote && <div className="px-2 py-1.5 text-xs text-muted-foreground">{cutNote}</div>}
                </SelectContent>
            </Select>
            {/* Fail fast and visibly: a failed option fetch otherwise reads
                as an inexplicably empty dropdown. */}
            {loadError != null && (
                <p className="text-xs text-destructive" role="alert">
                    Failed to load {column.label} options: {String((loadError as Error)?.message ?? loadError)}
                </p>
            )}
            <FieldErrors column={column} errors={field.state.meta.errors} id={errorId} />
        </div>
    );
}

interface ParentFieldProps {
    column: Column;
    join: Join;
    form: AnyReactFormApi;
    schema: SchemaContextValue;
    isRequired: boolean;
    isInsert: boolean;
}

function ParentField({ column, join, form, schema, isRequired, isInsert }: ParentFieldProps) {
    const name = column.name;
    const destColumn = join.destinationColumnNames[0];
    const { search, setSearch, debounced, open, onOpenChange } = useFkSearch();

    const parentData = useTableRef(schema, join.destinationTable, destColumn, debounced, open);

    // Subscribe to the current FK value at hook level (form.Field's children is
    // a render prop, so hooks can't live inside it).
    const currentValue = useStore(form.store, (s: { values: Record<string, unknown> }) => s.values?.[name]);
    const currentInWindow = currentValue == null || currentValue === ''
        || parentData.data.some((r: TableRefValue) => String(r.key) === String(currentValue));
    // When the stored FK points outside the fetched window, resolve its label
    // with a single-row lookup so the Select shows the stored value instead of
    // a misleading placeholder.
    const lookup = useTableRefValue(
        schema,
        join.destinationTable,
        destColumn,
        !parentData.loading && !currentInWindow ? currentValue : null,
    );

    const errorId = `${name}-error`;

    const term = debounced.trim();
    const filteredRows = parentData.serverSearch || !term
        ? parentData.data
        : parentData.data.filter((r: TableRefValue) => matchesLabel(r, 'key', term));

    // The currently selected parent must always have a matching item so the
    // closed Select can display it — even when it's outside the fetched window
    // (lookup above) or filtered out by the search term. Until the lookup
    // resolves, the raw key; when it finds no row (the FK dangles), the key
    // marked as matching nothing (T-07).
    const selectedRow: TableRefValue | null = currentValue == null || currentValue === ''
        ? null
        : parentData.data.find((r: TableRefValue) => String(r.key) === String(currentValue))
            ?? lookup.value
            ?? { key: String(currentValue), label: storedRefText(currentValue, lookup, schema.findTable(join.destinationTable)?.label ?? join.destinationTable, column.paramType) };

    return (
        <form.Field
            name={name}
            validators={fieldValidators(column, isRequired, isInsert)}
            children={(field: AnyFieldApi) => (
                <FkSelectShell
                    field={field}
                    column={column}
                    isRequired={isRequired}
                    errorId={errorId}
                    value={selectControlValue(field.state.value, !isRequired)}
                    onValueChange={(val) => field.handleChange(val === NONE_VALUE ? null : val)}
                    search={search}
                    setSearch={setSearch}
                    onOpenChange={onOpenChange}
                    loadError={parentData.error}
                    cutNote={parentData.truncated ? cutListText(parentData.data.length, parentData.serverSearch) : null}
                >
                    {!isRequired && (
                        <SelectItem value={NONE_VALUE} className="text-muted-foreground">(none)</SelectItem>
                    )}
                    {selectedRow && !filteredRows.some((r: TableRefValue) => String(r.key) === String(selectedRow.key)) && (
                        <SelectItem value={String(selectedRow.key)}>{selectedRow.label}</SelectItem>
                    )}
                    {filteredRows.map((row: TableRefValue) => (
                        <SelectItem key={row.key} value={String(row.key)}>
                            {row.label}
                        </SelectItem>
                    ))}
                    {filteredRows.length === 0 && (
                        <div className="px-2 py-1.5 text-xs text-muted-foreground">No matches.</div>
                    )}
                </FkSelectShell>
            )}
        />
    );
}

interface CompositeParentFieldProps {
    column: Column;
    join: Join;
    form: AnyReactFormApi;
    schema: SchemaContextValue;
    isRequired: boolean;
    isInsert: boolean;
}

/**
 * Dropdown for composite foreign keys. One <Select> per FK (rendered on the anchor
 * column); selecting a parent row writes every `join.sourceColumnNames[i]` on the
 * form to the matching destination column value. Member columns render no input.
 */
function CompositeParentField({ column, join, form, schema, isRequired, isInsert }: CompositeParentFieldProps) {
    const sourceCols = useMemo(() => join.sourceColumnNames ?? [], [join.sourceColumnNames]);
    const destCols = useMemo(() => join.destinationColumnNames ?? [], [join.destinationColumnNames]);

    const { search, setSearch, debounced, open, onOpenChange } = useFkSearch();

    // The current selection keyed by DESTINATION column name (the hook resolves and
    // sorts by destination columns). Form values are stored by SOURCE column, paired
    // positionally with destination columns.
    const currentValues: Record<string, unknown> = useStore(
        form.store,
        (s: { values: Record<string, unknown> }) => {
            const out: Record<string, unknown> = {};
            for (let i = 0; i < sourceCols.length; i++) out[destCols[i]] = s.values?.[sourceCols[i]];
            return out;
        },
    );

    const parents = useCompositeTableRef(schema, join.destinationTable, destCols, {
        search: debounced,
        enabled: open,
        currentValues,
    });

    // Build the currently selected route from the form state of every source column.
    // Shared encoder with the row producer (useCompositeTableRef -> rowIdOf), so the
    // selected route always matches a parent row's route.
    const currentRoute: string = useMemo(() => {
        const vals: unknown[] = [];
        for (let i = 0; i < sourceCols.length; i++) {
            const v = currentValues[destCols[i]];
            if (v === undefined || v === null || v === '') return '';
            vals.push(v);
        }
        return encodeRouteParts(vals);
    }, [currentValues, sourceCols, destCols]);

    const term = debounced.trim();
    const filteredRows = parents.serverSearch || !term
        ? parents.data
        : parents.data.filter((r) => r.label.toLowerCase().includes(term.toLowerCase()));

    const onChange = (route: string) => {
        const match = parents.data.find((r) => r.route === route);
        if (!match) return;
        for (let i = 0; i < sourceCols.length; i++) {
            const destCol = destCols[i];
            const srcCol = sourceCols[i];
            form.setFieldValue(srcCol, match.values[destCol]);
        }
    };

    const errorId = `${column.name}-error`;

    // Register a validator on the anchor source column so a required composite FK
    // can't submit empty. onChange writes every source column via setFieldValue,
    // so validating the anchor is sufficient to gate the whole FK.
    return (
        <form.Field
            name={column.name}
            validators={fieldValidators(column, isRequired, isInsert)}
            children={(field: AnyFieldApi) => (
                <FkSelectShell
                    field={field}
                    column={column}
                    isRequired={isRequired}
                    errorId={errorId}
                    value={currentRoute}
                    onValueChange={onChange}
                    search={search}
                    setSearch={setSearch}
                    onOpenChange={onOpenChange}
                    loadError={parents.error}
                    composite={{ cols: sourceCols.length }}
                    cutNote={parents.truncated ? cutListText(parents.data.length, parents.serverSearch) : null}
                >
                    {/* The stored key with no row among the options (still loading,
                        or an orphan, T-07) keeps an item, so the closed Select
                        shows the key, marked when no row has it, never blank. */}
                    {currentRoute !== '' && !filteredRows.some((row) => row.route === currentRoute) && (
                        <SelectItem value={currentRoute}>
                            {parents.unmatched
                                ? unmatchedKeyText(destCols.map((c) => String(currentValues[c])).join(' · '), schema.findTable(join.destinationTable)?.label ?? join.destinationTable)
                                : destCols.map((c) => String(currentValues[c])).join(' · ')}
                        </SelectItem>
                    )}
                    {filteredRows.map((row) => (
                        <SelectItem key={row.route} value={row.route}>
                            {row.label}
                        </SelectItem>
                    ))}
                    {filteredRows.length === 0 && (
                        <div className="px-2 py-1.5 text-xs text-muted-foreground">No matches.</div>
                    )}
                </FkSelectShell>
            )}
        />
    );
}

function FieldErrors({ column, errors, id }: { column: Column; errors: unknown[]; id?: string }) {
    const messages = fieldDisplayMessages(column.name, column.label, errors);
    if (messages.length === 0) return null;
    return (
        <div id={id} role="alert">
            {messages.map((message) => (
                <p key={message} className="text-xs text-destructive">
                    {message}
                </p>
            ))}
        </div>
    );
}
