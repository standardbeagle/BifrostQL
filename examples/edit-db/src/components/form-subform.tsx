import { useMemo, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useFetcher } from '../common/fetcher';
import { useEditorQueryKey } from '../lib/query-keys';
import { useDeleteMutation } from '../hooks/useDeleteMutation';
import type { Join, Table } from '../types/schema';
import type { FormDefinition, FormSubform } from '../lib/form-definition';
import { childFilterPlan, childPrefill } from '../lib/form-subform';
import { assertGraphQlName, singleJoinSelection } from '../lib/query-builder';
import { isComposite, isFkMember } from '../lib/fk';
import { joinedRowLabel } from '../lib/row-label';
import { useSchema } from '../hooks/useSchema';
import { pkFilterFor, rowIdOf } from '../lib/row-id';
import { formatColumnValue } from '../lib/format-value';
import { FormRunnerView } from './form-runner';
import { ConfirmDialog } from './confirm-dialog';
import { UnmatchedKey } from './empty-value';
import { UnsavedEditsProvider, useDiscardGuard, useReportUnsavedEdits } from '../hooks/useUnsavedEdits';

interface Props { parent: Table; child: Table; subform: FormSubform; row: Record<string, unknown>; }

function childFormDefinition(child: Table): FormDefinition {
  return {
    table: child.name,
    title: child.label,
    columns: 1,
    fields: child.columns.map((column) => ({
      column: column.name,
      label: column.label,
      control: column.paramType.startsWith('Boolean') ? 'checkbox' : column.paramType.startsWith('Int') || column.paramType.startsWith('Float') || column.paramType.startsWith('Decimal') ? 'number' : 'text',
      readOnly: column.isReadOnly || column.isIdentity,
      // The runner adds the schema rule (isFieldRequired, insert vs update).
      required: column.required === true,
      include: true,
    })),
  };
}

/** Related child rows in a form. The selected parent values are always passed as GraphQL variables. */
export function FormSubformPanel({ parent, child, subform, row }: Props) {
  const fetcher = useFetcher();
  const editorKey = useEditorQueryKey();
  const queryClient = useQueryClient();
  const remove = useDeleteMutation(child);
  const [activeForm, setActiveForm] = useState<{ kind: 'create' | 'edit'; row?: Record<string, unknown>; index?: number } | null>(null);
  // Delete asks first, and a refusal or server error is shown, never dropped.
  const [pendingDelete, setPendingDelete] = useState<Record<string, unknown> | null>(null);
  const [deleteError, setDeleteError] = useState<string | null>(null);
  // The open child form's unsaved values, passed on to the parent form.
  const [childDirty, setChildDirty] = useState(false);
  useReportUnsavedEdits(childDirty);
  const { ask, dialog: discardDialog } = useDiscardGuard(childDirty);
  const join = useMemo<Join>(() => ({ name: subform.relationship, fieldName: subform.relationship, sourceColumnNames: subform.parentColumns, destinationTable: child.name, destinationColumnNames: subform.childColumns }), [subform, child.name]);
  const plan = useMemo(() => childFilterPlan(parent, child, join, row), [parent, child, join, row]);
  const schema = useSchema();
  // A child column that is a single-column foreign key shows its linked row's
  // label, as the grid's FK cell does: the row read brings the linked row in
  // through the grid's own selection (singleJoinSelection).
  const fkByColumn = useMemo(() => new Map(child.columns.flatMap((c) => {
    const fk = (child.singleJoins ?? []).find((j) => !isComposite(j) && isFkMember(j, c.name));
    const linked = fk && schema.findTable(fk.destinationTable);
    // A linked table the schema does not know has no label to select.
    return fk && linked ? [[c.name, { join: fk, table: linked }] as const] : [];
  })), [child, schema]);
  const fields = useMemo(() => child.columns.map((c) => {
    assertGraphQlName(c.name, 'form subform field');
    const fk = fkByColumn.get(c.name);
    const selection = fk ? singleJoinSelection(fk.join, fk.table) : null;
    return selection ? `${c.name} ${selection}` : c.name;
  }), [child, fkByColumn]);
  const cellText = (r: Record<string, unknown>, c: Table['columns'][number]) => {
    const fk = fkByColumn.get(c.name);
    const linked = fk ? r[fk.join.fieldName ?? fk.join.destinationTable] as Record<string, unknown> | null | undefined : undefined;
    const label = fk ? joinedRowLabel(linked ?? undefined, fk.table) : '';
    if (label) return label;
    // A key the read selected a link for, whose link came back empty, names
    // no row (T-07): say so rather than show it like any other key.
    const value = r[c.name];
    if (fk && linked === null && value !== null && value !== undefined && singleJoinSelection(fk.join, fk.table) !== null) {
      return <UnmatchedKey value={value} paramType={c.paramType} tableLabel={fk.table.label}>{formatColumnValue(value, c)}</UnmatchedKey>;
    }
    return formatColumnValue(value, c);
  };
  // The join columns hold the parent's key on every row, and shown through
  // their FK label they read as the parent's label column: an order's status
  // under "Order Id" (UI-041). The child form hides them too (hiddenFields).
  const shownColumns = child.columns.filter((c) => !subform.childColumns.includes(c.name));
  const query = useMemo(() => {
    if (!plan) return null;
    assertGraphQlName(child.name, 'form subform table');
    return `query FormSubform_${child.name}(${plan.params.join(', ')}) { ${child.name}(filter: ${plan.filter}) { data { ${fields.join(' ')} } } }`;
  }, [child.name, fields, plan]);
  const key = editorKey('formSubform', query, plan?.variables);
  const { data, isLoading, error } = useQuery({ queryKey: key, queryFn: () => fetcher.query<Record<string, { data: Record<string, unknown>[] }>>(query!, plan!.variables), enabled: !!query });
  const definition = useMemo(() => childFormDefinition(child), [child]);
  const prefill = useMemo(() => childPrefill(join, row), [join, row]);
  if (!plan) return <p className={classes.notice}>Related records unavailable: this relationship is incomplete.</p>;
  // An open child form stays through a re-read of the list, failed or not.
  if (isLoading && !activeForm) return <p className={classes.notice}>Loading {subform.label}…</p>;
  if (error && !activeForm) return <p role="alert" className={classes.error}>Failed to load {subform.label}: {(error as Error).message}</p>;
  const rows = data?.[child.name]?.data ?? [];
  const deleteRow = async (childRow: Record<string, unknown>) => {
    setDeleteError(null);
    const pk = pkFilterFor(childRow, child);
    if (!pk) {
      setDeleteError("This record has no complete key, so it can't be deleted.");
      return;
    }
    try {
      await remove.deleteRow(pk);
    } catch (e) {
      setDeleteError(`Delete failed: ${e instanceof Error ? e.message : String(e)}`);
      return;
    }
    await queryClient.invalidateQueries({ queryKey: key });
  };
  const closeChildForm = async () => {
    setActiveForm(null);
    await queryClient.invalidateQueries({ queryKey: key });
  };
  return <section className={classes.root} aria-label={subform.label}>
    <h3 className={classes.title}>{subform.label}</h3>
    <button type="button" className={classes.addBtn} onClick={() => {
      const add = () => setActiveForm({ kind: 'create' });
      // Over an open new record this keeps that form, so nothing is lost.
      if (activeForm?.kind === 'edit') ask(add);
      else add();
    }}>Add {subform.label}</button>
    {deleteError && <p role="alert" className={classes.error}>{deleteError}</p>}
    {activeForm ? <div className={classes.childForm}>
      <UnsavedEditsProvider onChange={setChildDirty}>
      <FormRunnerView
        key={activeForm.kind === 'create' ? 'create' : rowIdOf(activeForm.row!, child, activeForm.index ?? 0)}
        table={child}
        schema={schema}
        definition={definition}
        hiddenFields={subform.childColumns}
        scope={plan}
        initialValues={activeForm.kind === 'create' ? prefill : undefined}
        startInNewMode={activeForm.kind === 'create'}
        initialPkRoute={activeForm.kind === 'edit' ? rowIdOf(activeForm.row!, child, activeForm.index ?? 0) : undefined}
        onClose={() => { void closeChildForm(); }}
      />
      </UnsavedEditsProvider>
    </div> : rows.length === 0 ? <p className={classes.notice}>No related records.</p> : subform.mode === 'grid' ? (
      <table className={classes.table}><thead><tr>{shownColumns.map((c) => <th key={c.name} className={classes.cell}>{c.label}</th>)}<th className={classes.cell}><span className="sr-only">Actions</span></th></tr></thead><tbody>{rows.map((r, index) => <tr key={rowIdOf(r, child, index)}>{shownColumns.map((c) => <td key={c.name} className={classes.cell}>{cellText(r, c)}</td>)}<td className={classes.cell}><span className={classes.actions}><button type="button" className={classes.rowBtn} onClick={() => setActiveForm({ kind: 'edit', row: r, index })}>Edit</button><button type="button" className={classes.rowBtn} onClick={() => setPendingDelete(r)} disabled={remove.isPending}>Delete</button></span></td></tr>)}</tbody></table>
    ) : <div>{rows.map((r, index) => <article key={rowIdOf(r, child, index)} className={classes.card}>{shownColumns.map((c) => <div key={c.name}><strong>{c.label}: </strong>{cellText(r, c)}</div>)}<span className={classes.actions}><button type="button" className={classes.rowBtn} onClick={() => setActiveForm({ kind: 'edit', row: r, index })}>Edit</button><button type="button" className={classes.rowBtn} onClick={() => setPendingDelete(r)} disabled={remove.isPending}>Delete</button></span></article>)}</div>}
    {discardDialog}
    <ConfirmDialog
      open={pendingDelete !== null}
      onOpenChange={(open) => { if (!open) setPendingDelete(null); }}
      title={`Delete this row from ${child.label ?? child.name}?`}
      description="This can't be undone."
      confirmLabel="Delete"
      variant="destructive"
      isPending={remove.isPending}
      onConfirm={() => { const target = pendingDelete; setPendingDelete(null); if (target) void deleteRow(target); }}
    />
  </section>;
}
// Theme-token classes (see form-runner.tsx): follows light/dark mode.
const classes = {
  root: 'mt-5 pt-3 border-t border-border',
  title: 'mb-2 text-[15px]',
  notice: 'text-[13px] text-muted-foreground',
  error: 'text-[13px] text-destructive',
  table: 'w-full border-collapse text-[13px]',
  cell: 'p-[5px] text-left border-b border-border',
  card: 'mb-2 p-2 border border-border rounded-md text-[13px]',
  childForm: 'min-h-[420px] mt-2 border border-border rounded-md',
  // Edit and Delete ran together as "EditDelete".
  actions: 'inline-flex gap-2',
  // Bare buttons read as text: "Add Order Lines" looked like a second heading
  // and Edit / Delete like words in the row (R2-04). The runner's own buttons.
  addBtn: 'mb-2 px-3 py-1.5 border border-border rounded-md bg-transparent text-[13px] cursor-pointer hover:bg-muted',
  rowBtn: 'px-2 py-0.5 border border-border rounded-md bg-transparent text-xs cursor-pointer hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50',
} as const;
