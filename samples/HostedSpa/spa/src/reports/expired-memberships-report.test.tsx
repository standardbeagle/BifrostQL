import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { PathProvider } from '@standardbeagle/virtual-router';
import { AppShellProvider } from '@bifrostql/app-shell';
import type { AppMetadata } from '@bifrostql/app-shell';
import { ExpiredMembershipsReport } from './expired-memberships-report';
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
 * `main.member_memberships` entity with its term fields and `status` flag.
 */
const sampleMetadata: AppMetadata = {
  entities: {
    'main.member_memberships': {
      label: 'Member Memberships',
      displayFields: ['member_id'],
      fields: {
        member_id: { widget: 'fk-lookup', group: 'Membership' },
        plan_id: { widget: 'fk-lookup', group: 'Membership' },
        start_date: { widget: 'date', group: 'Membership' },
        end_date: { widget: 'date', group: 'Membership' },
        status: { widget: 'select', group: 'Membership' },
        tenant_id: {
          widget: 'fk-lookup',
          group: 'Admin',
          visible: false,
          readOnly: true,
        },
      },
      grid: {
        defaultColumns: ['member_id', 'plan_id', 'end_date', 'status'],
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
            member_memberships: [
              {
                member_membership_id: 9,
                member_id: 2,
                plan_id: 1,
                end_date: '2025-01-01',
                status: 'expired',
              },
            ],
          },
        }),
    } as Response);
  });
}

function renderReport() {
  return render(
    <PathProvider path="/reports/expired-memberships">
      <AppShellProvider config={{ endpoint: ENDPOINT }}>
        <ExpiredMembershipsReport />
      </AppShellProvider>
    </PathProvider>,
  );
}

describe('ExpiredMembershipsReport', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('renders the metadata-driven expired memberships table', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(READ_ONLY));

    // Act
    renderReport();

    // Assert
    await waitFor(() =>
      expect(
        screen.getByTestId('expired-memberships-report'),
      ).toBeInTheDocument(),
    );
    expect(screen.getByTestId('bifrost-table')).toBeInTheDocument();
    expect(
      screen.getByRole('heading', { name: 'Expired Memberships' }),
    ).toBeInTheDocument();
  });

  it('queries member_memberships filtered to expired status only', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(READ_ONLY));

    // Act
    renderReport();

    // Assert
    await waitFor(() => {
      const query = graphqlRequests.find((r) =>
        /\bmember_memberships\b/.test(r.query),
      );
      expect(query).toBeDefined();
      expect(query!.query).toContain('$filter');
      expect(filterOf(query!)).toBe('{"status":{"_eq":"expired"}}');
    });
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
