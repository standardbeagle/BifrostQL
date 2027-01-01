import { useMemo } from 'react';
import { useNavigate } from '@standardbeagle/virtual-router';
import {
  buildColumns,
  useAppMetadata,
} from '@bifrostql/app-shell';
import {
  BifrostTable,
  useBifrostMutation,
  buildUpdateMutation,
} from '@bifrostql/react';
import type { RowAction } from '@bifrostql/react';
import { readableFields } from './finance-fields';
import { useWriteFeedback, WriteFeedbackRegion } from '../common/write-feedback';
import { useTable, withTables } from '../common/tables';
import { keyOf, rowPath } from '../common/rows';

/** Qualified entity key of the membership_plans entity in the overlay. */
const PLANS_ENTITY_KEY = 'main.membership_plans';

/**
 * Metadata-driven membership-plan roster screen.
 *
 * Columns are derived from the `main.membership_plans` entity in the
 * app-metadata overlay via {@link buildColumns} — they appear only because the
 * overlay declares those fields, never from hardcoded names. Data is rendered
 * with the `@bifrostql/react` {@link BifrostTable}. Each row offers a View
 * action routing to the plan detail screen, and — when the server allows the
 * caller to update `is_active` — a Deactivate action wired to an update mutation that
 * sets `is_active` to `false` (a plan is deactivated, never deleted, so
 * existing memberships keep their plan reference).
 *
 * Mirrors the `MemberList` screen structure. Must be mounted within an
 * `AppShellProvider`, inside `AppLayout` / `ProtectedRoute`.
 */
function PlanListScreen() {
  const navigate = useNavigate();
  const { entities, isLoading, isError, error } = useAppMetadata();

  const entity = entities[PLANS_ENTITY_KEY];
  const plans = useTable(PLANS_ENTITY_KEY);
  const queryName = plans.name;

  // Columns are overlay-driven, less any the server will not let the caller
  // read.
  const columns = useMemo(() => {
    if (!entity) {
      return [];
    }
    const built = buildColumns(entity);
    const allowed = readableFields(
      built.map((column) => column.field),
      plans,
    );
    return built.filter((column) => allowed.includes(column.field));
  }, [entity, plans]);

  const canCreate = plans.can('create');
  const canDeactivate = plans.can('update') && plans.writable('is_active');

  const deactivate = useBifrostMutation(buildUpdateMutation(queryName), {
    invalidateQueries: [queryName],
  });

  const feedback = useWriteFeedback();

  const rowActions = useMemo<RowAction[]>(() => {
    const actions: RowAction[] = [
      {
        label: 'View',
        onClick: (row) => navigate(`/plans/${rowPath(plans, row)}`),
      },
    ];
    if (canDeactivate) {
      actions.push({
        label: 'Deactivate',
        onClick: (row) => {
          // A row action gives no other signal — without this the button
          // appears to work, the list refetches unchanged, and a denied write
          // is indistinguishable from a successful one.
          void feedback.run(
            () =>
              deactivate.mutateAsync({
                detail: {
                  ...keyOf(plans, row),
                  is_active: plans.value('is_active', false),
                },
              }),
            'Plan deactivated.',
          );
        },
      });
    }
    return actions;
  }, [navigate, plans, canDeactivate, deactivate, feedback]);

  if (isLoading) {
    return <p data-testid="plan-list-loading">Loading plans…</p>;
  }

  if (isError) {
    return (
      <p role="alert" data-testid="plan-list-error">
        Failed to load app metadata: {error?.message}
      </p>
    );
  }

  if (!entity) {
    return (
      <p role="alert" data-testid="plan-list-missing">
        The membership_plans entity is not declared in the app-metadata overlay.
      </p>
    );
  }

  return (
    <section data-testid="plan-list">
      <h2>{entity.label ?? 'Membership Plans'}</h2>

      <WriteFeedbackRegion feedback={feedback} testId="plan-list-write" />

      {canCreate ? (
        <div className="plan-list__actions">
          <button type="button" onClick={() => navigate('/plans/new')}>
            New plan
          </button>
        </div>
      ) : null}

      <BifrostTable
        table={queryName}
        columns={columns}
        rowActions={rowActions}
        onRowClick={(row) => navigate(`/plans/${rowPath(plans, row)}`)}
      />
    </section>
  );
}

export const PlanList = withTables(PlanListScreen);
