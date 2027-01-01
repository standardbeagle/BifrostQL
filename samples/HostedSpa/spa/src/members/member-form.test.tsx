import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { PathProvider, Routes, Route } from '@standardbeagle/virtual-router';
import { AppShellProvider } from '@bifrostql/app-shell';
import type { AppMetadata } from '@bifrostql/app-shell';
import { MemberForm } from './member-form';
import { buildMemberFormFields } from './member-form-fields';
import {
  answerSchemaQuery,
  NOT_ADMIN,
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
 * App-metadata overlay shaped like the committed
 * `membership-manager.appmetadata.json`: contact fields, a `status` select,
 * and admin-only (`visible: false`) `tenant_id` / `deleted_at` audit fields.
 */
const sampleMetadata: AppMetadata = {
  entities: {
    'main.members': {
      label: 'Members',
      displayFields: ['first_name', 'last_name'],
      fields: {
        first_name: { widget: 'text', group: 'Identity' },
        last_name: { widget: 'text', group: 'Identity' },
        email: { widget: 'text', group: 'Contact' },
        phone: { widget: 'text', group: 'Contact' },
        status: { widget: 'select', group: 'Membership' },
        joined_on: { widget: 'datepicker', group: 'Membership' },
        household_id: { widget: 'fk-lookup', group: 'Membership' },
        tenant_id: {
          widget: 'fk-lookup',
          group: 'Admin',
          visible: false,
          readOnly: true,
          helpText: 'Owning club. Admin-only, system-managed.',
        },
        deleted_at: {
          widget: 'datepicker',
          group: 'Admin',
          visible: false,
          readOnly: true,
          helpText: 'Soft-delete timestamp. Admin-only audit field.',
        },
      },
    },
  },
};

/** Records the GraphQL request bodies the form issues. */
let graphqlRequests: Array<{ query: string; variables: unknown }>;


/** Wrap rows in the server's paged envelope (`{ total, data }`). */
function paged(rows: unknown[], total = rows.length) {
  return { total, data: rows };
}

function createFetchMock(
  identity: TestIdentity | null,
  metadata: AppMetadata = sampleMetadata,
  memberRow: Record<string, unknown> | null = null,
  options: { mutationFails?: boolean } = {},
) {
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
        json: () => Promise.resolve(metadata),
      } as Response);
    }

    // GraphQL request from the form (single-member load or mutation).
    const body = init?.body
      ? (JSON.parse(init.body as string) as {
          query: string;
          variables: unknown;
        })
      : null;
    if (body) {
      graphqlRequests.push(body);
      if (/\bmutation\b/.test(body.query)) {
        if (options.mutationFails) {
          // A GraphQL-level rejection — how a policy denial arrives.
          return Promise.resolve({
            ok: true,
            status: 200,
            statusText: 'OK',
            json: () =>
              Promise.resolve({ errors: [{ message: 'member write denied' }] }),
          } as Response);
        }
        return Promise.resolve({
          ok: true,
          status: 200,
          statusText: 'OK',
          json: () =>
            Promise.resolve({ data: { members: 1 } }),
        } as Response);
      }
    }
    // A query: return the single member row when provided.
    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () =>
        Promise.resolve({
          data: {
            members: paged(memberRow ? [memberRow] : [])},
        }),
    } as Response);
  });
}

const adaRow = {
  member_id: 7,
  first_name: 'Ada',
  last_name: 'Lovelace',
  email: 'ada@example.com',
  phone: '555-0100',
  status: 'active',
  joined_on: '2024-01-01',
  household_id: 3,
  tenant_id: 1,
  deleted_at: null,
};

/**
 * Render `MemberForm` inside the same single `/members/:id` route the real
 * `App.tsx` uses, so `useParams()` resolves the `:id` route param. The sentinel
 * id `new` selects create mode — there is deliberately no separate
 * `/members/new` route (virtual-router's `:id` segment also matches `new`).
 */
function renderForm(path: string) {
  return render(
    <PathProvider path={path}>
      <AppShellProvider config={{ endpoint: ENDPOINT }}>
        <Routes>
          <Route path="/members/:id">
            <MemberForm />
          </Route>
        </Routes>
      </AppShellProvider>
    </PathProvider>,
  );
}

describe('buildMemberFormFields', () => {
  const entity = sampleMetadata.entities!['main.members'];

  it('orders fields by displayFields then declaration order', () => {
    // Act
    const fields = buildMemberFormFields(entity, true);

    // Assert: first_name/last_name lead (displayFields), rest follow.
    expect(fields.slice(0, 2).map((f) => f.name)).toEqual([
      'first_name',
      'last_name',
    ]);
    expect(fields.map((f) => f.name)).toContain('email');
  });

  it('omits admin-only (visible:false) fields for a non-admin session', () => {
    // Act
    const fields = buildMemberFormFields(entity, false);

    // Assert: tenant_id / deleted_at are gated out.
    const names = fields.map((f) => f.name);
    expect(names).not.toContain('tenant_id');
    expect(names).not.toContain('deleted_at');
    expect(names).toContain('email');
  });

  it('includes admin-only fields, flagged adminOnly + readOnly, for an admin', () => {
    // Act
    const fields = buildMemberFormFields(entity, true);
    const tenant = fields.find((f) => f.name === 'tenant_id');

    // Assert
    expect(tenant).toBeDefined();
    expect(tenant!.adminOnly).toBe(true);
    expect(tenant!.readOnly).toBe(true);
  });
});

describe('MemberForm', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('renders a metadata-driven create form on /members/new', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith(NO_FINANCE));

    // Act
    renderForm('/members/new');

    // Assert: fields come from the overlay, not hardcoded.
    await waitFor(() =>
      expect(screen.getByTestId('member-form')).toBeInTheDocument(),
    );
    expect(screen.getByLabelText('first_name')).toBeInTheDocument();
    expect(screen.getByLabelText('email')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Create' })).toBeInTheDocument();
  });

  it('hides admin-only fields for a non-admin editing a member', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(
      identityWith(NOT_ADMIN),
      sampleMetadata,
      adaRow,
    );

    // Act
    renderForm('/members/7');

    // Assert: contact fields visible, admin-only audit fields are not.
    await waitFor(() =>
      expect(screen.getByDisplayValue('Ada')).toBeInTheDocument(),
    );
    expect(screen.queryByLabelText('tenant_id')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('deleted_at')).not.toBeInTheDocument();
  });

  it('shows admin-only fields as read-only for an admin editing a member', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(
      identityWith(),
      sampleMetadata,
      adaRow,
    );

    // Act
    renderForm('/members/7');

    // Assert: the admin-only audit field shows its value and is not editable. The
    // form has no rows to choose from, so the fk-lookup is a read-only input.
    await waitFor(() =>
      expect(screen.getByDisplayValue('Ada')).toBeInTheDocument(),
    );
    const tenantField = screen.getByLabelText('tenant_id');
    expect(tenantField).toHaveValue('1');
    expect(tenantField).toHaveAttribute('readonly');
  });

  it('issues an update mutation with edited values on Save', async () => {
    // Arrange
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
      sampleMetadata,
      adaRow,
    );
    renderForm('/members/7');
    await waitFor(() =>
      expect(screen.getByDisplayValue('Ada')).toBeInTheDocument(),
    );

    // Act: change the phone and save.
    const phone = screen.getByLabelText('phone');
    await user.clear(phone);
    await user.type(phone, '555-9999');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    // Assert: an update mutation carrying id + edited phone was sent.
    await waitFor(() => {
      const mutation = graphqlRequests.find((r) =>
        /\bupdate\b/.test(r.query),
      );
      expect(mutation).toBeDefined();
      const detail = (mutation!.variables as { detail: Record<string, unknown> })
        .detail;
      expect(detail.member_id).toBe(7);
      expect(detail.phone).toBe('555-9999');
    });
  });

  it('sends only the fields the operator changed', async () => {
    // A value sent back unchanged is still a write: the members state machine
    // refuses `status: active` from a caller who may not make transitions.
    globalThis.fetch = createFetchMock(identityWith(), sampleMetadata, adaRow);
    const user = userEvent.setup();
    renderForm('/members/7');
    await waitFor(() =>
      expect(screen.getByDisplayValue('555-0100')).toBeInTheDocument(),
    );

    await user.clear(screen.getByLabelText('phone'));
    await user.type(screen.getByLabelText('phone'), '555-0199');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => {
      const mutation = graphqlRequests.find((r) =>
        /\bmutation\b/.test(r.query),
      );
      expect(mutation?.variables).toEqual({
        detail: { member_id: 7, phone: '555-0199' },
      });
    });
  });

  it('issues an insert mutation on Create', async () => {
    // Arrange
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(identityWith(NO_FINANCE));
    renderForm('/members/new');
    await waitFor(() =>
      expect(screen.getByTestId('member-form')).toBeInTheDocument(),
    );

    // Act
    await user.type(screen.getByLabelText('first_name'), 'Grace');
    await user.click(screen.getByRole('button', { name: 'Create' }));

    // Assert
    await waitFor(() => {
      const mutation = graphqlRequests.find((r) =>
        /\binsert\b/.test(r.query),
      );
      expect(mutation).toBeDefined();
      const detail = (mutation!.variables as { detail: Record<string, unknown> })
        .detail;
      expect(detail.first_name).toBe('Grace');
    });
  });

  it('deactivates the member from the form via an update mutation', async () => {
    // Arrange
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
      sampleMetadata,
      adaRow,
    );
    renderForm('/members/7');
    await waitFor(() =>
      expect(screen.getByDisplayValue('Ada')).toBeInTheDocument(),
    );

    // Act
    await user.click(screen.getByRole('button', { name: 'Deactivate' }));

    // Assert: an update mutation setting status=inactive was sent.
    await waitFor(() => {
      const mutation = graphqlRequests.find(
        (r) =>
          /\bupdate\b/.test(r.query) &&
          (r.variables as { detail: Record<string, unknown> }).detail
            .status === 'inactive',
      );
      expect(mutation).toBeDefined();
      expect(
        (mutation!.variables as { detail: Record<string, unknown> }).detail.member_id,
      ).toBe(7);
    });
  });

  it('reports a rejected save and keeps the edited values', async () => {
    // Arrange: the server rejects the update.
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
      sampleMetadata,
      adaRow,
      { mutationFails: true },
    );
    renderForm('/members/7');
    await waitFor(() =>
      expect(screen.getByDisplayValue('Ada')).toBeInTheDocument(),
    );

    // Act
    await user.clear(screen.getByLabelText('first_name'));
    await user.type(screen.getByLabelText('first_name'), 'Adah');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    // Assert: the rejection is visible and the edit is not thrown away.
    await waitFor(() =>
      expect(screen.getByTestId('member-form-write-error')).toHaveTextContent(
        'member write denied',
      ),
    );
    expect(screen.getByLabelText('first_name')).toHaveValue('Adah');
  });

  it('reports a rejected deactivate instead of looking like it worked', async () => {
    // Arrange: the server rejects the deactivating update.
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
      sampleMetadata,
      adaRow,
      { mutationFails: true },
    );
    renderForm('/members/7');
    await waitFor(() =>
      expect(screen.getByDisplayValue('Ada')).toBeInTheDocument(),
    );

    // Act
    await user.click(screen.getByRole('button', { name: 'Deactivate' }));

    // Assert
    await waitFor(() =>
      expect(screen.getByTestId('member-form-write-error')).toHaveTextContent(
        'member write denied',
      ),
    );
  });

  it('does not offer Deactivate to a read-only member', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(
      identityWith(READ_ONLY),
      sampleMetadata,
      adaRow,
    );

    // Act
    renderForm('/members/7');

    // Assert
    await waitFor(() =>
      expect(screen.getByDisplayValue('Ada')).toBeInTheDocument(),
    );
    expect(
      screen.queryByRole('button', { name: 'Deactivate' }),
    ).not.toBeInTheDocument();
  });
});
