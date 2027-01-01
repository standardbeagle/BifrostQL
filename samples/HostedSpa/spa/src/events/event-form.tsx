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
import { buildEventFormFields } from './event-form-fields';
import { useWriteFeedback, WriteFeedbackRegion } from '../common/write-feedback';
import { useIsAdmin, useTable, withTables } from '../common/tables';
import {
  changedValues,
  insertDetail,
  keyOf,
  routeFilter,
} from '../common/rows';

/** Qualified entity key of the events entity in the overlay. */
const EVENTS_ENTITY_KEY = 'main.events';

/** Route param value that selects create mode (`/events/new`). */
const CREATE_PARAM = 'new';

/**
 * Metadata-driven event create / edit / detail form.
 *
 * Mode is derived from the `:id` route param: `new` → create, any other value
 * → edit (without a Save button when the server does not let the caller write). In
 * edit mode the event row is loaded with {@link useBifrostQuery} filtered by its
 * key. Fields — and their visibility — come entirely from the `main.events`
 * overlay via {@link buildEventFormFields}: `created_at` and `tenant_id`
 * (`visible: false`) are admin-only and shown read-only only to callers
 * the server grants the `admin` role. Each field renders through {@link FieldControl}
 * so text/textarea/datepicker/number widgets are picked from metadata.
 *
 * Saving routes through {@link useBifrostMutation}: an insert mutation in
 * create mode, an update mutation (carrying the row's key and the changed fields) in edit mode.
 *
 * Mirrors the `PlanForm` screen. Must be mounted within an `AppShellProvider`,
 * inside `AppLayout` / `ProtectedRoute`.
 */
function EventFormScreen() {
  const navigate = useNavigate();
  const params = useParams();
  const { entities, isLoading: metadataLoading, isError, error } =
    useAppMetadata();
  const tenantId = useSession().identity?.tenantId;
  const isAdmin = useIsAdmin();
  const events = useTable(EVENTS_ENTITY_KEY);
  const queryName = events.name;

  const rawId = params.id;
  const isCreate = rawId === CREATE_PARAM || rawId === undefined;
  const eventId = isCreate ? undefined : rawId;

  const entity = entities[EVENTS_ENTITY_KEY];
  const canSave = events.can(isCreate ? 'create' : 'update');

  // The overlay says which fields there are; the server says which of them
  // this caller may read and write.
  const formFields = useMemo(
    () =>
      (entity ? buildEventFormFields(entity, isAdmin) : [])
        .filter((field) => events.readable(field.name))
        .map((field) => ({
          ...field,
          readOnly: field.readOnly || !events.writable(field.name),
        })),
    [entity, isAdmin, events],
  );
  const editableNames = formFields
    .filter((field) => !field.readOnly)
    .map((field) => field.name);

  // Load the existing event in edit mode.
  const eventQuery = useBifrostQuery<Array<Record<string, unknown>>>(
    queryName,
    {
      fields: [
        ...new Set([...events.keys, ...formFields.map((f) => f.name)]),
      ],
      filter: routeFilter(events, eventId),
      pagination: { limit: 1 },
      enabled: !isCreate && formFields.length > 0,
    },
  );
  const loadedRow = eventQuery.data?.[0];

  // Local edit buffer, seeded once from the loaded row.
  const [values, setValues] = useState<Record<string, unknown>>({});
  const [seededFor, setSeededFor] = useState<string | null>(null);
  if (!isCreate && loadedRow && seededFor !== eventId) {
    setValues({ ...loadedRow });
    setSeededFor(eventId ?? null);
  }

  const insert = useBifrostMutation(buildInsertMutation(queryName), {
    invalidateQueries: [queryName],
    onSuccess: () => navigate('/events'),
  });
  const update = useBifrostMutation(buildUpdateMutation(queryName), {
    invalidateQueries: [queryName],
    onSuccess: () => navigate('/events'),
  });

  const feedback = useWriteFeedback();

  const setField = (name: string, value: unknown) => {
    setValues((prev) => ({ ...prev, [name]: value }));
  };

  const handleSubmit = (e: React.FormEvent<HTMLFormElement>) => {
    e.preventDefault();
    if (!canSave) {
      return;
    }
    const detail = isCreate
      ? insertDetail(
          events,
          Object.fromEntries(editableNames.map((name) => [name, values[name]])),
          tenantId,
        )
      : {
          ...keyOf(events, loadedRow!),
          ...changedValues(events, editableNames, values, loadedRow!),
        };
    // Nothing changed: there is nothing to ask the server to write.
    if (!isCreate && Object.keys(detail).length === events.keys.length) {
      navigate('/events');
      return;
    }
    // A refused save keeps the entered values and says why.
    void feedback.run(
      () => (isCreate ? insert : update).mutateAsync({ detail }),
      isCreate ? 'Event created.' : 'Event saved.',
    );
  };

  if (metadataLoading) {
    return <p data-testid="event-form-loading">Loading…</p>;
  }

  if (isError) {
    return (
      <p role="alert" data-testid="event-form-error">
        Failed to load app metadata: {error?.message}
      </p>
    );
  }

  if (!entity) {
    return (
      <p role="alert" data-testid="event-form-missing">
        The events entity is not declared in the app-metadata overlay.
      </p>
    );
  }

  if (!isCreate && eventQuery.isLoading) {
    return <p data-testid="event-form-loading">Loading event…</p>;
  }

  if (!isCreate && !loadedRow) {
    return (
      <p role="alert" data-testid="event-form-not-found">
        Event not found.
      </p>
    );
  }

  const title = isCreate
    ? `New ${entity.label ?? 'Event'}`
    : `Edit ${entity.label ?? 'Event'}`;

  return (
    <section data-testid="event-form-screen">
      <h2>{title}</h2>
      <WriteFeedbackRegion feedback={feedback} testId="event-form-write" />
      <form data-testid="event-form" onSubmit={handleSubmit}>
        {formFields.map((field) => (
          <div key={field.name} data-testid={`event-field-${field.name}`}>
            <FieldControl
              name={field.name}
              field={{ ...field.field, readOnly: field.readOnly }}
              label={field.name}
              value={values[field.name]}
              onChange={(value) => setField(field.name, value)}
            />
            {field.adminOnly ? (
              <span
                className="event-form__admin-badge"
                data-testid={`event-field-${field.name}-admin`}
              >
                Admin-only
              </span>
            ) : null}
          </div>
        ))}

        <div className="event-form__actions">
          {canSave ? (
            <button type="submit">{isCreate ? 'Create' : 'Save'}</button>
          ) : null}
          <button type="button" onClick={() => navigate('/events')}>
            Cancel
          </button>
        </div>
      </form>
    </section>
  );
}

export const EventForm = withTables(EventFormScreen);
