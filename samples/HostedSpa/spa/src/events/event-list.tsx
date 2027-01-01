import { useMemo } from 'react';
import { useNavigate } from '@standardbeagle/virtual-router';
import {
  buildColumns,
  useAppMetadata,
} from '@bifrostql/app-shell';
import { BifrostTable } from '@bifrostql/react';
import type { RowAction } from '@bifrostql/react';
import { useTable, withTables } from '../common/tables';
import { rowPath } from '../common/rows';

/** Qualified entity key of the events entity in the overlay. */
const EVENTS_ENTITY_KEY = 'main.events';

/**
 * Metadata-driven event roster screen.
 *
 * Columns are derived from the `main.events` entity in the app-metadata overlay
 * via {@link buildColumns} — they appear only because the overlay declares
 * those fields, never from hardcoded names. Data is rendered with the
 * `@bifrostql/react` {@link BifrostTable}. Each row offers a View action
 * routing to the event form.
 *
 * Mirrors the `PlanList` screen structure. Must be mounted within an
 * `AppShellProvider`, inside `AppLayout` / `ProtectedRoute`.
 */
function EventListScreen() {
  const navigate = useNavigate();
  const { entities, isLoading, isError, error } = useAppMetadata();

  const entity = entities[EVENTS_ENTITY_KEY];
  const events = useTable(EVENTS_ENTITY_KEY);
  const queryName = events.name;

  const columns = useMemo(
    () => (entity ? buildColumns(entity) : []),
    [entity],
  );

  const canCreate = events.can('create');

  const rowActions = useMemo<RowAction[]>(
    () => [
      {
        label: 'View',
        onClick: (row) => navigate(`/events/${rowPath(events, row)}`),
      },
    ],
    [navigate, events],
  );

  if (isLoading) {
    return <p data-testid="event-list-loading">Loading events…</p>;
  }

  if (isError) {
    return (
      <p role="alert" data-testid="event-list-error">
        Failed to load app metadata: {error?.message}
      </p>
    );
  }

  if (!entity) {
    return (
      <p role="alert" data-testid="event-list-missing">
        The events entity is not declared in the app-metadata overlay.
      </p>
    );
  }

  return (
    <section data-testid="event-list">
      <h2>{entity.label ?? 'Events'}</h2>

      {canCreate ? (
        <div className="event-list__actions">
          <button type="button" onClick={() => navigate('/events/new')}>
            New event
          </button>
        </div>
      ) : null}

      <BifrostTable
        table={queryName}
        columns={columns}
        rowActions={rowActions}
        onRowClick={(row) => navigate(`/events/${rowPath(events, row)}`)}
      />
    </section>
  );
}

export const EventList = withTables(EventListScreen);
