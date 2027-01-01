import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { PathProvider } from '@standardbeagle/virtual-router';
import { AppShellProvider } from '@bifrostql/app-shell';
import type { AppMetadata } from '@bifrostql/app-shell';
import { UnpaidDuesReport } from './unpaid-dues-report';
import {
  answerSchemaQuery,
  NO_FINANCE,
  READ_ONLY,
  type ServerAnswer,
} from '../test-support/server-schema';

const ENDPOINT = 'http://localhost:5000/graphql';

/** Identity contract mirror — see app-shell `AppIdentity`. */
interface TestIdentity {
  id: string;
  provider: string;
  email: string;
  displayName: string;
  orgIds: string[];
  roles: string[];
  permissions: string[];
  claims: Record<string, unknown>;
  tenantId?: string;
  server?: ServerAnswer;
}

function identityWith(server: ServerAnswer = {}): TestIdentity {
  return {
    id: 'user-1',
    provider: 'local',
    email: 'officer@example.com',
    displayName: 'Test Officer',
    orgIds: [],
    roles: [],
    permissions: [],
    tenantId: '1',
    server,
    claims: {},
  };
}

/**
 * Overlay shaped like the committed `membership-manager.appmetadata.json`: the
 * `main.dues_invoices` entity with its billing fields and `status` flag.
 */
const sampleMetadata: AppMetadata = {
  entities: {
    'main.dues_invoices': {
      label: 'Dues Invoices',
      displayFields: ['member_id'],
      fields: {
        member_id: { widget: 'fk-lookup', group: 'Billing' },
        amount_cents: { widget: 'number', group: 'Billing' },
        issued_on: { widget: 'date', group: 'Billing' },
        due_on: { widget: 'date', group: 'Billing' },
        status: { widget: 'select', group: 'Billing' },
        tenant_id: {
          widget: 'fk-lookup',
          group: 'Admin',
          visible: false,
          readOnly: true,
        },
      },
      grid: {
        defaultColumns: ['member_id', 'amount_cents', 'due_on', 'status'],
      },
    },
  },
};

/** Records the GraphQL request bodies the table issues. */
let graphqlRequests: Array<{ query: string; variables: unknown }>;

/** A read's filter as JSON: `@bifrostql/react` sends it in `variables.filter`, never in the document. */
function filterOf(request: { variables: unknown }): string {
  return JSON.stringify((request.variables as { filter?: unknown } | null)?.filter ?? null);
}

function createFetchMock(identity: TestIdentity | null) {
  graphqlRequests = [];
  return vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const schema = answerSchemaQuery(init, identity?.server);
    if (schema) {
      return schema;
    }

    if (url.includes('/auth/session')) {
      if (identity === null) {
        return Promise.resolve({
          ok: false,
          status: 401,
          statusText: 'Unauthorized',
          json: () => Promise.resolve(null),
        } as Response);
      }
      return Promise.resolve({
        ok: true,
        status: 200,
        statusText: 'OK',
        json: () => Promise.resolve(identity),
      } as Response);
    }

    if (url.includes('/_app-metadata')) {
      return Promise.resolve({
        ok: true,
        status: 200,
        statusText: 'OK',
        json: () => Promise.resolve(sampleMetadata),
      } as Response);
    }

    if (init?.body) {
      graphqlRequests.push(
        JSON.parse(init.body as string) as {
          query: string;
          variables: unknown;
        },
      );
    }
    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () =>
        Promise.resolve({
          data: {
            dues_invoices: [
              {
                invoice_id: 7,
                member_id: 2,
                amount_cents: 5000,
                due_on: '2026-06-01',
                status: 'open',
              },
            ],
          },
        }),
    } as Response);
  });
}

function renderReport() {
  return render(
    <PathProvider path="/reports/unpaid-dues">
      <AppShellProvider config={{ endpoint: ENDPOINT }}>
        <UnpaidDuesReport />
      </AppShellProvider>
    </PathProvider>,
  );
}

describe('UnpaidDuesReport', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('renders the metadata-driven unpaid dues table', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(READ_ONLY));

    // Act
    renderReport();

    // Assert
    await waitFor(() =>
      expect(screen.getByTestId('unpaid-dues-report')).toBeInTheDocument(),
    );
    expect(screen.getByTestId('bifrost-table')).toBeInTheDocument();
    expect(
      screen.getByRole('heading', { name: 'Unpaid Dues' }),
    ).toBeInTheDocument();
  });

  it('queries dues_invoices filtered to open invoices only', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(READ_ONLY));

    // Act
    renderReport();

    // Assert
    await waitFor(() => {
      const query = graphqlRequests.find((r) =>
        /\bdues_invoices\b/.test(r.query),
      );
      expect(query).toBeDefined();
      expect(query!.query).toContain('$filter');
      expect(filterOf(query!)).toBe('{"status":{"_eq":"open"}}');
    });
  });

  it('hides the amount_cents column and never queries it for a non-finance session', async () => {
    // Arrange: a caller the server withholds the money columns from.
    globalThis.fetch = createFetchMock(identityWith(READ_ONLY));

    // Act
    renderReport();
    await waitFor(() =>
      expect(screen.getByTestId('bifrost-table')).toBeInTheDocument(),
    );

    // Assert: no amount_cents column header, non-finance columns remain.
    await waitFor(() =>
      expect(
        screen.queryByRole('columnheader', { name: /amount_cents/i }),
      ).not.toBeInTheDocument(),
    );
    expect(
      screen.getByRole('columnheader', { name: /status/i }),
    ).toBeInTheDocument();
    // No GraphQL query names the unreadable column.
    expect(
      graphqlRequests.find((r) => /amount_cents/.test(r.query)),
    ).toBeUndefined();
  });

  it('shows the amount_cents column for a finance session', async () => {
    // Arrange: a caller who may read and write the money columns.
    globalThis.fetch = createFetchMock(
      identityWith(),
    );

    // Act
    renderReport();
    await waitFor(() =>
      expect(screen.getByTestId('bifrost-table')).toBeInTheDocument(),
    );

    // Assert: the amount_cents column header is present.
    await waitFor(() =>
      expect(
        screen.getByRole('columnheader', { name: /amount_cents/i }),
      ).toBeInTheDocument(),
    );
  });

  it('renders no row actions — the report is read-only', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
    );

    // Act
    renderReport();

    // Assert
    await waitFor(() =>
      expect(screen.getByTestId('bifrost-table')).toBeInTheDocument(),
    );
    expect(screen.queryByText('Deactivate')).not.toBeInTheDocument();
    expect(screen.queryByText('View')).not.toBeInTheDocument();
  });
});
