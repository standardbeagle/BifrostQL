import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { PathProvider, Routes, Route } from '@standardbeagle/virtual-router';
import { AppShellProvider } from '@bifrostql/app-shell';
import type { AppMetadata } from '@bifrostql/app-shell';
import { PlanForm } from './plan-form';
import { buildPlanFormFields } from './plan-form-fields';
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
 * `main.membership_plans` entity with billing fields and an admin-only
 * (`visible: false`) `tenant_id`.
 */
const sampleMetadata: AppMetadata = {
  entities: {
    'main.membership_plans': {
      label: 'Membership Plans',
      displayFields: ['name'],
      fields: {
        name: { widget: 'text', group: 'Identity' },
        description: { widget: 'textarea', group: 'Identity' },
        billing_period: { widget: 'select', group: 'Billing' },
        price_cents: { widget: 'number', group: 'Billing' },
        is_active: { widget: 'checkbox', group: 'Billing' },
        tenant_id: {
          widget: 'fk-lookup',
          group: 'Admin',
          visible: false,
          readOnly: true,
          helpText: 'Owning club. Admin-only, system-managed.',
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
  planRow: Record<string, unknown> | null = null,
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
              Promise.resolve({ errors: [{ message: 'plan write denied' }] }),
          } as Response);
        }
        return Promise.resolve({
          ok: true,
          status: 200,
          statusText: 'OK',
          json: () =>
            Promise.resolve({ data: { membership_plans: 1 } }),
        } as Response);
      }
    }
    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () =>
        Promise.resolve({
          data: {
            membership_plans: paged(planRow ? [planRow] : [])},
        }),
    } as Response);
  });
}

const annualRow = {
  plan_id: 3,
  name: 'Annual',
  description: 'Full year membership',
  billing_period: 'annual',
  price_cents: 5000,
  is_active: 1,
  tenant_id: 1,
};

/**
 * Render `PlanForm` inside the same single `/plans/:id` route the real
 * `App.tsx` uses, so `useParams()` resolves the `:id` route param. The sentinel
 * id `new` selects create mode.
 */
function renderForm(path: string) {
  return render(
    <PathProvider path={path}>
      <AppShellProvider config={{ endpoint: ENDPOINT }}>
        <Routes>
          <Route path="/plans/:id">
            <PlanForm />
          </Route>
        </Routes>
      </AppShellProvider>
    </PathProvider>,
  );
}

describe('buildPlanFormFields', () => {
  const entity = sampleMetadata.entities!['main.membership_plans'];
  const everyColumn = () => true;
  const noMoney = (name: string) => name !== 'price_cents';

  it('orders fields by displayFields then declaration order', () => {
    // Act: a finance-holding session sees price_cents in the field set.
    const fields = buildPlanFormFields(entity, true, everyColumn);

    // Assert
    expect(fields[0].name).toBe('name');
    expect(fields.map((f) => f.name)).toContain('price_cents');
  });

  it('omits admin-only (visible:false) tenant_id for a non-admin session', () => {
    // Act: a writer session that also holds the finance permission.
    const fields = buildPlanFormFields(entity, false, everyColumn);

    // Assert
    const names = fields.map((f) => f.name);
    expect(names).not.toContain('tenant_id');
    expect(names).toContain('price_cents');
  });

  it('omits finance field price_cents for a non-finance session', () => {
    // Act: a caller the server withholds the money columns from.
    const fields = buildPlanFormFields(entity, false, noMoney);

    // Assert: price_cents is gated out, non-finance fields remain.
    const names = fields.map((f) => f.name);
    expect(names).not.toContain('price_cents');
    expect(names).toContain('name');
    expect(names).toContain('billing_period');
  });

  it('includes finance field price_cents for a finance session', () => {
    // Act
    const fields = buildPlanFormFields(entity, false, everyColumn);

    // Assert
    expect(fields.map((f) => f.name)).toContain('price_cents');
  });

  it('includes tenant_id flagged adminOnly + readOnly for an admin', () => {
    // Act
    const fields = buildPlanFormFields(entity, true, everyColumn);
    const tenant = fields.find((f) => f.name === 'tenant_id');

    // Assert
    expect(tenant).toBeDefined();
    expect(tenant!.adminOnly).toBe(true);
    expect(tenant!.readOnly).toBe(true);
  });
});

describe('PlanForm', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('renders a metadata-driven create form on /plans/new', async () => {
    // Arrange: a finance-holding writer sees the price_cents field.
    globalThis.fetch = createFetchMock(
      identityWith(),
    );

    // Act
    renderForm('/plans/new');

    // Assert
    await waitFor(() =>
      expect(screen.getByTestId('plan-form')).toBeInTheDocument(),
    );
    expect(screen.getByLabelText('name')).toBeInTheDocument();
    expect(screen.getByLabelText('price_cents')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Create' })).toBeInTheDocument();
  });

  it('hides the price_cents field for a non-finance writer', async () => {
    // Arrange: a caller the server withholds the money columns from.
    globalThis.fetch = createFetchMock(identityWith(NO_FINANCE));

    // Act
    renderForm('/plans/new');

    // Assert: the form renders but price_cents is gated out.
    await waitFor(() =>
      expect(screen.getByTestId('plan-form')).toBeInTheDocument(),
    );
    expect(screen.getByLabelText('name')).toBeInTheDocument();
    expect(screen.queryByLabelText('price_cents')).not.toBeInTheDocument();
  });

  it('issues an insert mutation on Create', async () => {
    // Arrange
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(identityWith(NO_FINANCE));
    renderForm('/plans/new');
    await waitFor(() =>
      expect(screen.getByTestId('plan-form')).toBeInTheDocument(),
    );

    // Act
    await user.type(screen.getByLabelText('name'), 'Monthly');
    await user.click(screen.getByRole('button', { name: 'Create' }));

    // Assert
    await waitFor(() => {
      const mutation = graphqlRequests.find((r) =>
        /\binsert\b/.test(r.query),
      );
      expect(mutation).toBeDefined();
      const detail = (mutation!.variables as { detail: Record<string, unknown> })
        .detail;
      expect(detail.name).toBe('Monthly');
      expect(detail.tenant_id).toBe(1);
    });
  });

  it('issues an update mutation with edited values on Save', async () => {
    // Arrange
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
      sampleMetadata,
      annualRow,
    );
    renderForm('/plans/3');
    await waitFor(() =>
      expect(screen.getByDisplayValue('Annual')).toBeInTheDocument(),
    );

    // Act
    const name = screen.getByLabelText('name');
    await user.clear(name);
    await user.type(name, 'Annual Plus');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    // Assert
    await waitFor(() => {
      const mutation = graphqlRequests.find((r) =>
        /\bupdate\b/.test(r.query),
      );
      expect(mutation).toBeDefined();
      const detail = (mutation!.variables as { detail: Record<string, unknown> })
        .detail;
      expect(detail.plan_id).toBe(3);
      expect(detail.name).toBe('Annual Plus');
    });
  });

  it('deactivates the plan via an update mutation setting is_active 0', async () => {
    // Arrange
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
      sampleMetadata,
      annualRow,
    );
    renderForm('/plans/3');
    await waitFor(() =>
      expect(screen.getByDisplayValue('Annual')).toBeInTheDocument(),
    );
    expect(screen.getByLabelText('is_active')).toBeChecked();

    // Act
    await user.click(screen.getByRole('button', { name: 'Deactivate' }));

    // Assert
    await waitFor(() => {
      const mutation = graphqlRequests.find(
        (r) =>
          /\bupdate\b/.test(r.query) &&
          (r.variables as { detail: Record<string, unknown> }).detail
            .is_active === 0,
      );
      expect(mutation).toBeDefined();
      expect(
        (mutation!.variables as { detail: Record<string, unknown> }).detail.plan_id,
      ).toBe(3);
    });
  });

  it('reports a rejected save and keeps the edited values', async () => {
    // Arrange: the server rejects the insert.
    const user = userEvent.setup();
    globalThis.fetch = createFetchMock(
      identityWith(NO_FINANCE),
      sampleMetadata,
      null,
      { mutationFails: true },
    );
    renderForm('/plans/new');
    await waitFor(() =>
      expect(screen.getByTestId('plan-form')).toBeInTheDocument(),
    );

    // Act
    await user.type(screen.getByLabelText('name'), 'Gold');
    await user.click(screen.getByRole('button', { name: 'Create' }));

    // Assert: the rejection is visible and the entered name survives.
    await waitFor(() =>
      expect(screen.getByTestId('plan-form-write-error')).toHaveTextContent(
        'plan write denied',
      ),
    );
    expect(screen.getByLabelText('name')).toHaveValue('Gold');
  });

  it('does not offer Save or Deactivate to a read-only session', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(
      identityWith(READ_ONLY),
      sampleMetadata,
      annualRow,
    );

    // Act
    renderForm('/plans/3');

    // Assert
    await waitFor(() =>
      expect(screen.getByDisplayValue('Annual')).toBeInTheDocument(),
    );
    expect(
      screen.queryByRole('button', { name: 'Save' }),
    ).not.toBeInTheDocument();
    expect(
      screen.queryByRole('button', { name: 'Deactivate' }),
    ).not.toBeInTheDocument();
  });
});
