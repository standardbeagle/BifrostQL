import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { PathProvider } from '@standardbeagle/virtual-router';
import { AppShellProvider } from '@bifrostql/app-shell';
import { Dashboard } from './dashboard';
import { MEMBERS_FINANCE } from '../membership-plans/finance-fields';
import { answerSchemaQuery } from '../test-support/server-schema';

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
}

function identityWith(permissions: string[]): TestIdentity {
  return {
    id: 'user-1',
    provider: 'local',
    email: 'officer@example.com',
    displayName: 'Test Officer',
    orgIds: [],
    roles: [],
    permissions,
    claims: {},
  };
}

/** Records the GraphQL request bodies the dashboard issues. */
let graphqlRequests: Array<{ query: string; variables: unknown }>;

/**
 * Builds a fetch mock that answers the session + app-metadata probes and then
 * routes each GraphQL query to a canned table response keyed by the table name
 * it selects. Each dashboard card issues its own `useBifrostQuery`, so the mock
 * inspects the query string to decide which fixture rows to return.
 */

/** Wrap rows in the server's paged envelope (`{ total, data }`). */
function paged(rows: unknown[], total = rows.length) {
  return { total, data: rows };
}

/** The row window the server applies to a query that names no `limit`. */
const SERVER_DEFAULT_ROW_WINDOW = 100;
const ACTIVE_MEMBER_COUNT = 250;
const OPEN_INVOICE_COUNT = 150;
const INVOICE_CENTS = 5000;

function rowsOf(count: number): Array<{ id: number }> {
  return Array.from({ length: count }, (_, i) => ({ id: i + 1 }));
}

function createFetchMock(
  identity: TestIdentity | null,
  options: { failingTable?: string } = {},
) {
  graphqlRequests = [];
  return vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const schema = answerSchemaQuery(init);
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
        json: () => Promise.resolve({ entities: {} }),
      } as Response);
    }

    const body = init?.body
      ? (JSON.parse(init.body as string) as {
          query: string;
          variables: unknown;
        })
      : { query: '', variables: undefined };
    if (init?.body) {
      graphqlRequests.push(body);
    }

    if (options.failingTable && body.query.includes(options.failingTable)) {
      return Promise.resolve({
        ok: false,
        status: 500,
        statusText: 'Internal Server Error',
        json: () => Promise.resolve({}),
      } as Response);
    }

    // More rows than the server's default 100-row window: 250 active members
    // and 150 open invoices of 5000 cents each, one upcoming renewal, four
    // attendance rows. The mock behaves like the server: a row query returns
    // at most its `limit` (default 100) rows while `total` carries the unpaged
    // count, and `<t>Aggregate` sums every matching row.
    const limitMatch = /\blimit:\s*(\d+)/.exec(body.query);
    const limit = limitMatch ? Number(limitMatch[1]) : SERVER_DEFAULT_ROW_WINDOW;
    const window = (rows: unknown[]) => paged(rows.slice(0, limit), rows.length);
    let data: Record<string, unknown> = {};
    if (/\bdues_invoicesAggregate\b/.test(body.query)) {
      data = {
        dues_invoicesAggregate: [
          {
            _count: OPEN_INVOICE_COUNT,
            _sum: { amount_cents: OPEN_INVOICE_COUNT * INVOICE_CENTS },
          },
        ],
      };
    } else if (/\bmembers\b/.test(body.query)) {
      data = { members: window(rowsOf(ACTIVE_MEMBER_COUNT)) };
    } else if (/\bdues_invoices\b/.test(body.query)) {
      const includesAmount = body.query.includes('amount_cents');
      data = {
        dues_invoices: window(
          rowsOf(OPEN_INVOICE_COUNT).map((row) => ({
            ...row,
            ...(includesAmount ? { amount_cents: INVOICE_CENTS } : {}),
          })),
        ),
      };
    } else if (/\bmember_memberships\b/.test(body.query)) {
      data = { member_memberships: window(rowsOf(1)) };
    } else if (/\bevent_attendance\b/.test(body.query)) {
      data = { event_attendance: window(rowsOf(4)) };
    }

    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data }),
    } as Response);
  });
}

function renderDashboard() {
  return render(
    <PathProvider path="/dashboard">
      <AppShellProvider
        config={{ endpoint: ENDPOINT, defaultQueryOptions: { retry: false } }}
      >
        <Dashboard />
      </AppShellProvider>
    </PathProvider>,
  );
}

describe('Dashboard', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('renders the membership count card from a mocked Bifrost response', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(['main.members.read']));

    // Act
    renderDashboard();

    // Assert
    await waitFor(() =>
      expect(screen.getByTestId('dashboard-members-card')).toHaveTextContent(
        '250',
      ),
    );
  });

  it('renders the unpaid dues count card from a mocked Bifrost response', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(['main.members.read']));

    // Act
    renderDashboard();

    // Assert
    await waitFor(() =>
      expect(screen.getByTestId('dashboard-dues-card')).toHaveTextContent('150'),
    );
  });

  it('renders the upcoming renewals count card from a mocked Bifrost response', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(['main.members.read']));

    // Act
    renderDashboard();

    // Assert
    await waitFor(() =>
      expect(
        screen.getByTestId('dashboard-renewals-card'),
      ).toHaveTextContent('1'),
    );
  });

  it('renders the recent attendance count card from a mocked Bifrost response', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(['main.members.read']));

    // Act
    renderDashboard();

    // Assert
    await waitFor(() =>
      expect(
        screen.getByTestId('dashboard-attendance-card'),
      ).toHaveTextContent('4'),
    );
  });

  it('shows the dues total for a finance session and queries amount_cents', async () => {
    // Arrange: a session WITH main.members.finance.
    globalThis.fetch = createFetchMock(
      identityWith(['main.members.read', MEMBERS_FINANCE]),
    );

    // Act
    renderDashboard();

    // Assert: every open invoice summed server-side (150 x 5000 cents), not one page.
    await waitFor(() =>
      expect(screen.getByTestId('dashboard-dues-card')).toHaveTextContent(
        '150 ($7500.00)',
      ),
    );
  });

  it('hides the dues total and never queries amount_cents for a non-finance session', async () => {
    // Arrange: a session WITHOUT main.members.finance.
    globalThis.fetch = createFetchMock(identityWith(['main.members.read']));

    // Act
    renderDashboard();
    await waitFor(() =>
      expect(screen.getByTestId('dashboard-dues-card')).toHaveTextContent('150'),
    );

    // Assert: no dollar amount rendered, and no GraphQL query named the
    // policy-read-denied amount_cents column.
    expect(screen.getByTestId('dashboard-dues-card')).not.toHaveTextContent(
      '$',
    );
    expect(
      graphqlRequests.find((r) => /amount_cents/.test(r.query)),
    ).toBeUndefined();
  });

  it('shows a failed dues query as an error, never as 0 or $0.00', async () => {
      // Arrange: a finance session whose dues query fails; the other three
      // metrics answer normally.
      globalThis.fetch = createFetchMock(
        identityWith(['main.members.read', MEMBERS_FINANCE]),
        { failingTable: 'dues_invoices' },
      );

      // Act
      renderDashboard();

      // Assert: the card says the metric could not be loaded — an operator
      // must not read a failed query as "no outstanding dues".
      await waitFor(() =>
        expect(
          screen.getByTestId('dashboard-dues-card-error'),
        ).toBeInTheDocument(),
      );
      const card = screen.getByTestId('dashboard-dues-card');
      expect(card).not.toHaveTextContent('$0.00');
      expect(card).not.toHaveTextContent(/\b0\b/);
      // One failed metric does not blank the others.
      expect(screen.getByTestId('dashboard-members-card')).toHaveTextContent(
        '250',
      );
  });

  it('links each card to its matching report screen', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(['main.members.read']));

    // Act
    renderDashboard();

    // Assert
    await waitFor(() =>
      expect(screen.getByTestId('dashboard')).toBeInTheDocument(),
    );
    expect(
      screen
        .getByTestId('dashboard-dues-card')
        .querySelector('a[href="#/reports/unpaid-dues"]'),
    ).not.toBeNull();
    expect(
      screen
        .getByTestId('dashboard-renewals-card')
        .querySelector('a[href="#/reports/upcoming-renewals"]'),
    ).not.toBeNull();
    expect(
      screen
        .getByTestId('dashboard-attendance-card')
        .querySelector('a[href="#/reports/attendance-by-event"]'),
    ).not.toBeNull();
  });
});
