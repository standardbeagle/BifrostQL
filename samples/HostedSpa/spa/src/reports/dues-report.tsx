import { useMemo } from 'react';
import {
  buildColumns,
  useAppMetadata,
} from '@bifrostql/app-shell';
import { BifrostTable } from '@bifrostql/react';
import type { TableFilter } from '@bifrostql/react';
import { readableFields } from '../membership-plans/finance-fields';
import { ExportButton } from '../exports/export-button';
import { useTable, withTables } from '../common/tables';

/** Props for {@link DuesReport}. */
export interface DuesReportProps {
  /** Qualified entity key in the app-metadata overlay (e.g. `main.dues_invoices`). */
  entityKey: string;
  /** Heading shown above the report table. */
  title: string;
  /**
   * Stable test id prefix. The section, and its loading/error/missing states,
   * are tagged `<testId>`, `<testId>-loading`, etc.
   */
  testId: string;
  /**
   * Server-side filter applied to the table: it narrows the report to its
   * subject rows (open invoices, near-term renewals, expired memberships).
   */
  filter: TableFilter;
}

/**
 * Read-only, filtered `BifrostTable` view over an existing overlay entity —
 * the shared body of the three dues/membership reports.
 *
 * Columns are derived from the entity's overlay metadata via
 * {@link buildColumns}, exactly like {@link import('../members/member-list').MemberList}
 * and {@link import('../membership-plans/plan-list').PlanList}; the report only
 * supplies a fixed `defaultFilter` and renders no row actions, so it is
 * strictly read-only.
 *
 * Must be mounted within an `AppShellProvider`, inside `AppLayout` /
 * `ProtectedRoute`.
 */
function DuesReportScreen({ entityKey, title, testId, filter }: DuesReportProps) {
  const { entities, isLoading, isError, error } = useAppMetadata();
  const table = useTable(entityKey);
  const queryName = table.name;

  const entity = entities[entityKey];

  // Less any column the server will not let the caller read.
  const columns = useMemo(() => {
    if (!entity) {
      return [];
    }
    const built = buildColumns(entity);
    const allowed = readableFields(
      built.map((column) => column.field),
      table,
    );
    return built.filter((column) => allowed.includes(column.field));
  }, [entity, table]);

  if (isLoading) {
    return <p data-testid={`${testId}-loading`}>Loading {title}…</p>;
  }

  if (isError) {
    return (
      <p role="alert" data-testid={`${testId}-error`}>
        Failed to load app metadata: {error?.message}
      </p>
    );
  }

  if (!entity) {
    return (
      <p role="alert" data-testid={`${testId}-missing`}>
        The {entityKey} entity is not declared in the app-metadata overlay.
      </p>
    );
  }

  return (
    <section data-testid={testId}>
      <h2>{title}</h2>
      <ExportButton
        queryName={queryName}
        columns={columns}
        filter={filter}
        fileName={testId}
        testId={`${testId}-export`}
      />
      <BifrostTable
        table={queryName}
        columns={columns}
        defaultFilter={filter}
      />
    </section>
  );
}

export const DuesReport = withTables(DuesReportScreen);
