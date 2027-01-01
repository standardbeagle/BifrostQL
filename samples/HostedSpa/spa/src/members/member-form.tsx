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
import { buildMemberFormFields } from './member-form-fields';
import { useWriteFeedback, WriteFeedbackRegion } from '../common/write-feedback';
import { useIsAdmin, useTable, withTables } from '../common/tables';
import {
  changedValues,
  insertDetail,
  keyOf,
  routeFilter,
} from '../common/rows';

/** Qualified entity key of the members entity in the app-metadata overlay. */
const MEMBERS_ENTITY_KEY = 'main.members';

/** Status value a deactivated member is set to. */
const INACTIVE_STATUS = 'inactive';

/** Route param value that selects create mode (`/members/new`). */
const CREATE_PARAM = 'new';

/**
 * Metadata-driven member create / edit / detail form.
 *
 * Mode is derived from the `:id` route param: `new` → create, any other value
 * → edit (without a Save button when the server does not let the caller write). In
 * edit mode the member row is loaded with {@link useBifrostQuery} filtered by its
 * key. Fields — and crucially their *visibility* — come entirely from the
 * `main.members` overlay via {@link buildMemberFormFields}: `visible: false`
 * fields (`tenant_id`, `deleted_at`, …) are the admin-only/audit fields and are
 * shown only to callers
 * the server grants the `admin` role, always read-only. Each
 * field renders through {@link FieldControl} so scalar/date/select/fk widgets
 * are picked from metadata, never hardcoded.
 *
 * Saving routes through {@link useBifrostMutation}: an insert mutation in
 * create mode, an update mutation (carrying the row's key and the changed fields) in edit mode. The
 * Deactivate action — offered in edit mode when the server allows that write, mirroring the list
 * screen's row action — is an update mutation setting `status` to `inactive`.
 *
 * Must be mounted within an `AppShellProvider` and is intended to sit inside
 * `AppLayout` / `ProtectedRoute`.
 */
function MemberFormScreen() {
  const navigate = useNavigate();
  const params = useParams();
  const { entities, isLoading: metadataLoading, isError, error } =
    useAppMetadata();
  const tenantId = useSession().identity?.tenantId;
  const isAdmin = useIsAdmin();
  const members = useTable(MEMBERS_ENTITY_KEY);
  const queryName = members.name;

  const rawId = params.id;
  const isCreate = rawId === CREATE_PARAM || rawId === undefined;
  const memberId = isCreate ? undefined : rawId;

  const entity = entities[MEMBERS_ENTITY_KEY];
  const canSave = members.can(isCreate ? 'create' : 'update');

  const canDeactivate =
    !isCreate && members.can('update') && members.writable('status');

  // The overlay says which fields there are; the server says which of them
  // this caller may read and write.
  const formFields = useMemo(
    () =>
      (entity ? buildMemberFormFields(entity, isAdmin) : [])
        .filter((field) => members.readable(field.name))
        .map((field) => ({
          ...field,
          readOnly: field.readOnly || !members.writable(field.name),
        })),
    [entity, isAdmin, members],
  );
  const editableNames = formFields
    .filter((field) => !field.readOnly)
    .map((field) => field.name);

  // Load the existing member in edit mode: the overlay-driven form fields plus
  // the table's key, which the filter matches.
  const memberQuery = useBifrostQuery<Array<Record<string, unknown>>>(
    queryName,
    {
      fields: [
        ...new Set([...members.keys, ...formFields.map((f) => f.name)]),
      ],
      filter: routeFilter(members, memberId),
      pagination: { limit: 1 },
      enabled: !isCreate && formFields.length > 0,
    },
  );
  const loadedRow = memberQuery.data?.[0];

  // Local edit buffer. Seeded from the loaded row once it arrives; tracked with
  // a sentinel so a late-arriving row hydrates the form exactly once.
  const [values, setValues] = useState<Record<string, unknown>>({});
  const [seededFor, setSeededFor] = useState<string | null>(null);
  if (!isCreate && loadedRow && seededFor !== memberId) {
    setValues({ ...loadedRow });
    setSeededFor(memberId ?? null);
  }

  const insert = useBifrostMutation(buildInsertMutation(queryName), {
    invalidateQueries: [queryName],
    onSuccess: () => navigate('/members'),
  });
  const update = useBifrostMutation(buildUpdateMutation(queryName), {
    invalidateQueries: [queryName],
    onSuccess: () => navigate('/members'),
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
          members,
          Object.fromEntries(editableNames.map((name) => [name, values[name]])),
          tenantId,
        )
      : {
          ...keyOf(members, loadedRow!),
          ...changedValues(members, editableNames, values, loadedRow!),
        };
    // Nothing changed: there is nothing to ask the server to write.
    if (!isCreate && Object.keys(detail).length === members.keys.length) {
      navigate('/members');
      return;
    }
    // A rejected save leaves the edit buffer intact — the mutation's
    // `onSuccess` navigate only fires when the write actually landed.
    await feedback.run(
      () =>
        isCreate
          ? insert.mutateAsync({ detail })
          : update.mutateAsync({ detail }),
      isCreate ? 'Member created.' : 'Member saved.',
    );
  };

  const handleDeactivate = async () => {
    if (!canDeactivate) {
      return;
    }
    await feedback.run(
      () =>
        update.mutateAsync({
          detail: { ...keyOf(members, loadedRow!), status: INACTIVE_STATUS },
        }),
      'Member deactivated.',
    );
  };

  if (metadataLoading) {
    return <p data-testid="member-form-loading">Loading…</p>;
  }

  if (isError) {
    return (
      <p role="alert" data-testid="member-form-error">
        Failed to load app metadata: {error?.message}
      </p>
    );
  }

  if (!entity) {
    return (
      <p role="alert" data-testid="member-form-missing">
        The members entity is not declared in the app-metadata overlay.
      </p>
    );
  }

  if (!isCreate && memberQuery.isLoading) {
    return <p data-testid="member-form-loading">Loading member…</p>;
  }

  if (!isCreate && !loadedRow) {
    return (
      <p role="alert" data-testid="member-form-not-found">
        Member not found.
      </p>
    );
  }

  const title = isCreate
    ? `New ${entity.label ?? 'Member'}`
    : `Edit ${entity.label ?? 'Member'}`;

  return (
    <section data-testid="member-form-screen">
      <h2>{title}</h2>
      <WriteFeedbackRegion feedback={feedback} testId="member-form-write" />
      <form
        data-testid="member-form"
        onSubmit={(e) => {
          void handleSubmit(e);
        }}
      >
        {formFields.map((field) => (
          <div key={field.name} data-testid={`member-field-${field.name}`}>
            <FieldControl
              name={field.name}
              field={{ ...field.field, readOnly: field.readOnly }}
              label={field.name}
              value={values[field.name]}
              onChange={(value) => setField(field.name, value)}
            />
            {field.adminOnly ? (
              <span
                className="member-form__admin-badge"
                data-testid={`member-field-${field.name}-admin`}
              >
                Admin-only
              </span>
            ) : null}
          </div>
        ))}

        <div className="member-form__actions">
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
          <button type="button" onClick={() => navigate('/members')}>
            Cancel
          </button>
        </div>
      </form>
    </section>
  );
}

export const MemberForm = withTables(MemberFormScreen);
