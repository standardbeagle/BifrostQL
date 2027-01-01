import { useMemo, useState } from 'react';
import { useNavigate, useParams } from '@standardbeagle/virtual-router';
import {
  FieldControl,
  useAppMetadata,
  useSession,
} from '@bifrostql/app-shell';
import {
  useBifrostQuery,
  useBifrostMutation,
  buildInsertMutation,
  buildUpdateMutation,
} from '@bifrostql/react';
import { buildPlanFormFields } from './plan-form-fields';
import { useWriteFeedback, WriteFeedbackRegion } from '../common/write-feedback';
import { useIsAdmin, useTable, withTables } from '../common/tables';
import {
  changedValues,
  insertDetail,
  keyOf,
  routeFilter,
} from '../common/rows';

/** Qualified entity key of the membership_plans entity in the overlay. */
const PLANS_ENTITY_KEY = 'main.membership_plans';

/** Route param value that selects create mode (`/plans/new`). */
const CREATE_PARAM = 'new';

/**
 * Metadata-driven membership-plan create / edit / detail form.
 *
 * Mode is derived from the `:id` route param: `new` → create, any other value
 * → edit (without a Save button when the server does not let the caller write). In
 * edit mode the plan row is loaded with {@link useBifrostQuery} filtered by its key.
 * Fields — and their visibility — come entirely from the
 * `main.membership_plans` overlay via {@link buildPlanFormFields}: `tenant_id`
 * (`visible: false`) is admin-only and shown read-only only to callers
 * the server grants the `admin` role. Each field renders through {@link FieldControl} so
 * scalar/textarea/number/checkbox/select widgets are picked from metadata.
 *
 * Saving routes through {@link useBifrostMutation}: an insert mutation in
 * create mode, an update mutation (carrying the row's key and the changed fields) in edit mode. The
 * Deactivate action — offered in edit mode when the server allows that write, mirroring the list
 * screen's row action — is an update mutation setting `is_active` to `false`.
 *
 * Mirrors the `MemberForm` screen. Must be mounted within an
 * `AppShellProvider`, inside `AppLayout` / `ProtectedRoute`.
 */
function PlanFormScreen() {
  const navigate = useNavigate();
  const params = useParams();
  const { entities, isLoading: metadataLoading, isError, error } =
    useAppMetadata();
  const tenantId = useSession().identity?.tenantId;
  const isAdmin = useIsAdmin();
  const plans = useTable(PLANS_ENTITY_KEY);
  const queryName = plans.name;

  const rawId = params.id;
  const isCreate = rawId === CREATE_PARAM || rawId === undefined;
  const planId = isCreate ? undefined : rawId;

  const entity = entities[PLANS_ENTITY_KEY];
  const canSave = plans.can(isCreate ? 'create' : 'update');

  const canDeactivate =
    !isCreate && plans.can('update') && plans.writable('is_active');

  // The overlay says which fields there are; the server says which of them
  // this caller may read and write.
  const formFields = useMemo(
    () =>
      (entity
        ? buildPlanFormFields(entity, isAdmin, plans.readable)
        : []
      ).map((field) => ({
          ...field,
          readOnly: field.readOnly || !plans.writable(field.name),
        })),
    [entity, isAdmin, plans],
  );
  const editableNames = formFields
    .filter((field) => !field.readOnly)
    .map((field) => field.name);

  // Load the existing plan in edit mode.
  const planQuery = useBifrostQuery<Array<Record<string, unknown>>>(
    queryName,
    {
      fields: [
        ...new Set([...plans.keys, ...formFields.map((f) => f.name)]),
      ],
      filter: routeFilter(plans, planId),
      pagination: { limit: 1 },
      enabled: !isCreate && formFields.length > 0,
    },
  );
  const loadedRow = planQuery.data?.[0];

  // Local edit buffer, seeded once from the loaded row.
  const [values, setValues] = useState<Record<string, unknown>>({});
  const [seededFor, setSeededFor] = useState<string | null>(null);
  if (!isCreate && loadedRow && seededFor !== planId) {
    setValues({ ...loadedRow });
    setSeededFor(planId ?? null);
  }

  const insert = useBifrostMutation(buildInsertMutation(queryName), {
    invalidateQueries: [queryName],
    onSuccess: () => navigate('/plans'),
  });
  const update = useBifrostMutation(buildUpdateMutation(queryName), {
    invalidateQueries: [queryName],
    onSuccess: () => navigate('/plans'),
  });

  const feedback = useWriteFeedback();

  const setField = (name: string, value: unknown) => {
    setValues((prev) => ({ ...prev, [name]: value }));
  };

  const handleSubmit = async (e: React.FormEvent<HTMLFormElement>) => {
    e.preventDefault();
    if (!canSave) {
      return;
    }
    const detail = isCreate
      ? insertDetail(
          plans,
          Object.fromEntries(editableNames.map((name) => [name, values[name]])),
          tenantId,
        )
      : {
          ...keyOf(plans, loadedRow!),
          ...changedValues(plans, editableNames, values, loadedRow!),
        };
    // Nothing changed: there is nothing to ask the server to write.
    if (!isCreate && Object.keys(detail).length === plans.keys.length) {
      navigate('/plans');
      return;
    }
    // A rejected save leaves the edit buffer intact — the mutation's
    // `onSuccess` navigate only fires when the write actually landed.
    await feedback.run(
      () =>
        isCreate
          ? insert.mutateAsync({ detail })
          : update.mutateAsync({ detail }),
      isCreate ? 'Plan created.' : 'Plan saved.',
    );
  };

  const handleDeactivate = async () => {
    if (!canDeactivate) {
      return;
    }
    await feedback.run(
      () =>
        update.mutateAsync({
          detail: { ...keyOf(plans, loadedRow!), is_active: plans.value('is_active', false) },
        }),
      'Plan deactivated.',
    );
  };

  if (metadataLoading) {
    return <p data-testid="plan-form-loading">Loading…</p>;
  }

  if (isError) {
    return (
      <p role="alert" data-testid="plan-form-error">
        Failed to load app metadata: {error?.message}
      </p>
    );
  }

  if (!entity) {
    return (
      <p role="alert" data-testid="plan-form-missing">
        The membership_plans entity is not declared in the app-metadata overlay.
      </p>
    );
  }

  if (!isCreate && planQuery.isLoading) {
    return <p data-testid="plan-form-loading">Loading plan…</p>;
  }

  if (!isCreate && !loadedRow) {
    return (
      <p role="alert" data-testid="plan-form-not-found">
        Plan not found.
      </p>
    );
  }

  const title = isCreate
    ? `New ${entity.label ?? 'Plan'}`
    : `Edit ${entity.label ?? 'Plan'}`;

  return (
    <section data-testid="plan-form-screen">
      <h2>{title}</h2>
      <WriteFeedbackRegion feedback={feedback} testId="plan-form-write" />
      <form
        data-testid="plan-form"
        onSubmit={(e) => {
          void handleSubmit(e);
        }}
      >
        {formFields.map((field) => (
          <div key={field.name} data-testid={`plan-field-${field.name}`}>
            <FieldControl
              name={field.name}
              field={{ ...field.field, readOnly: field.readOnly }}
              label={field.name}
              value={values[field.name]}
              onChange={(value) => setField(field.name, value)}
            />
            {field.adminOnly ? (
              <span
                className="plan-form__admin-badge"
                data-testid={`plan-field-${field.name}-admin`}
              >
                Admin-only
              </span>
            ) : null}
          </div>
        ))}

        <div className="plan-form__actions">
          {canSave ? (
            <button type="submit">{isCreate ? 'Create' : 'Save'}</button>
          ) : null}
          {canDeactivate ? (
            <button
              type="button"
              onClick={() => {
                void handleDeactivate();
              }}
            >
              Deactivate
            </button>
          ) : null}
          <button type="button" onClick={() => navigate('/plans')}>
            Cancel
          </button>
        </div>
      </form>
    </section>
  );
}

export const PlanForm = withTables(PlanFormScreen);
