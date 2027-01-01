import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { PathProvider } from '@standardbeagle/virtual-router';
import App from './App';
import { HashPathProvider } from './common/hash-path-provider';
import {
  answerSchemaQuery,
  type ServerAnswer,
} from './test-support/server-schema';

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
    email: 'admin@example.com',
    displayName: 'Seeded Admin',
    orgIds: [],
    roles: [],
    permissions: [],
    tenantId: '1',
    server,
    claims: {},
  };
}

/**
 * Builds a fetch mock answering `/auth/session`, `/auth/logout`, the
 * app-metadata probe, and GraphQL queries with empty fixtures. The session is
 * authenticated or not per the `identity` argument.
 */
function createFetchMock(
  identity: TestIdentity | null,
  /** The session a successful `/auth/login` opens. */
  afterLogin?: TestIdentity,
  /** Entities of the app-metadata overlay. */
  entities: Record<string, unknown> = {},
) {
  return vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const schema = answerSchemaQuery(init, identity?.server);
    if (schema) {
      return schema;
    }

    if (url.includes('/auth/login')) {
      const body = JSON.parse(init?.body as string) as Record<string, unknown>;
      const accepted = Boolean(body.login && body.password && afterLogin);
      if (accepted) {
        identity = afterLogin!;
      }
      return Promise.resolve({
        ok: accepted,
        status: accepted ? 204 : 400,
        statusText: accepted ? 'No Content' : 'Bad Request',
        json: () => Promise.resolve(null),
      } as Response);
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

    if (url.includes('/auth/logout')) {
      if (init?.method !== 'POST') {
        return Promise.reject(new Error(`unexpected method for ${url}`));
      }
      identity = null;
      return Promise.resolve({
        ok: true,
        status: 200,
        statusText: 'OK',
        json: () => Promise.resolve({}),
      } as Response);
    }

    if (url.includes('/_app-metadata')) {
      return Promise.resolve({
        ok: true,
        status: 200,
        statusText: 'OK',
        json: () => Promise.resolve({ entities }),
      } as Response);
    }

    // GraphQL: empty result for every query.
    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data: {} }),
    } as Response);
  });
}

describe('App auth gating', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    window.location.hash = '';
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('renders the login screen for an unauthenticated session', async () => {
    // Arrange
    const fetchMock = createFetchMock(null);
    globalThis.fetch = fetchMock;

    // Act
    render(
      <PathProvider path="/">
        <App />
      </PathProvider>,
    );

    // Assert: the gate redirects to the login screen.
    await waitFor(() =>
      expect(screen.getByTestId('login-screen')).toBeInTheDocument(),
    );
    // Nothing the server would refuse: no links to gated screens, no overlay read.
    expect(screen.queryByRole('link')).not.toBeInTheDocument();
    expect(
      fetchMock.mock.calls.filter(([url]) =>
        String(url).includes('/_app-metadata'),
      ),
    ).toEqual([]);
  });

  it('renders the app and exposes logout for an authenticated session', async () => {
    // Arrange
    globalThis.fetch = createFetchMock(identityWith());

    // Act
    render(
      <PathProvider path="/">
        <App />
      </PathProvider>,
    );

    // Assert: the app chrome renders and a logout control is present.
    await waitFor(() =>
      expect(screen.getByTestId('app-layout-identity')).toBeInTheDocument(),
    );
    expect(
      screen.getByRole('button', { name: /log out/i }),
    ).toBeInTheDocument();
    expect(screen.queryByTestId('login-screen')).not.toBeInTheDocument();
  });

  // The session of the sample's own login carries no permissions.
  it.each([
    ['/', 'dashboard'],
    ['/members', 'member-list-missing'],
  ])('opens %s to a signed-in session with no permissions', async (path, testId) => {
    globalThis.fetch = createFetchMock(identityWith());

    render(
      <PathProvider path={path}>
        <App />
      </PathProvider>,
    );

    await waitFor(() =>
      expect(screen.getByTestId(testId)).toBeInTheDocument(),
    );
    expect(screen.queryByText(/403/)).not.toBeInTheDocument();
  });

  it('reaches the member list from the navigation', async () => {
    window.location.hash = '';
    globalThis.fetch = createFetchMock(identityWith(), undefined, {
      'main.members': { label: 'Members', fields: {} },
    });
    render(
      <HashPathProvider>
        <App />
      </HashPathProvider>,
    );

    await userEvent.click(
      await screen.findByRole('link', { name: 'Members' }),
    );

    await waitFor(() =>
      expect(screen.getByTestId('member-list')).toBeInTheDocument(),
    );
    expect(window.location.hash).toBe('#/members');
  });

  it('opens the screen the address names', async () => {
    window.location.hash = '#/members';
    globalThis.fetch = createFetchMock(identityWith());

    render(
      <HashPathProvider>
        <App />
      </HashPathProvider>,
    );

    await waitFor(() =>
      expect(screen.getByTestId('member-list-missing')).toBeInTheDocument(),
    );
  });

  it('leaves the login screen once the sign-in succeeds', async () => {
    globalThis.fetch = createFetchMock(null, identityWith());
    render(
      <PathProvider path="/">
        <App />
      </PathProvider>,
    );
    await waitFor(() =>
      expect(screen.getByTestId('login-screen')).toBeInTheDocument(),
    );

    await userEvent.type(screen.getByLabelText(/email/i), 'admin@example.com');
    await userEvent.type(screen.getByLabelText(/password/i), 'secret');
    await userEvent.click(screen.getByRole('button', { name: /sign in/i }));

    await waitFor(() =>
      expect(screen.getByTestId('dashboard')).toBeInTheDocument(),
    );
    expect(screen.queryByTestId('login-screen')).not.toBeInTheDocument();
  });

  it('returns to the page first asked for once the sign-in succeeds', async () => {
    window.location.hash = '#/members';
    globalThis.fetch = createFetchMock(null, identityWith(), {
      'main.members': { label: 'Members', fields: {} },
    });
    render(
      <HashPathProvider>
        <App />
      </HashPathProvider>,
    );

    await userEvent.type(await screen.findByLabelText('Email'), 'a@b.example');
    await userEvent.type(screen.getByLabelText('Password'), 'secret');
    await userEvent.click(screen.getByRole('button', { name: 'Sign in' }));

    await waitFor(() =>
      expect(screen.getByTestId('member-list')).toBeInTheDocument(),
    );
    expect(window.location.hash).toBe('#/members');
  });

  it('starts at the dashboard after a sign-out and a new sign-in', async () => {
    window.location.hash = '#/members';
    globalThis.fetch = createFetchMock(identityWith(), identityWith(), {
      'main.members': { label: 'Members', fields: {} },
    });
    render(
      <HashPathProvider>
        <App />
      </HashPathProvider>,
    );

    await userEvent.click(
      await screen.findByRole('button', { name: /log out/i }),
    );
    await userEvent.type(await screen.findByLabelText('Email'), 'a@b.example');
    await userEvent.type(screen.getByLabelText('Password'), 'secret');
    await userEvent.click(screen.getByRole('button', { name: 'Sign in' }));

    await waitFor(() =>
      expect(screen.getByTestId('dashboard')).toBeInTheDocument(),
    );
  });

  it('keeps the screen until the sign-out is known, then asks to sign in', async () => {
    window.location.hash = '#/members';
    const answer = createFetchMock(identityWith(), identityWith(), {
      'main.members': { label: 'Members', fields: {} },
    });
    // The session read after the sign-out waits until the test lets it through.
    let signedOut = false;
    let letThrough = () => {};
    const held = new Promise<void>((resolve) => {
      letThrough = resolve;
    });
    const heldRead = vi.fn();
    globalThis.fetch = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      signedOut ||= url.includes('/auth/logout');
      if (signedOut && url.includes('/auth/session')) {
        heldRead();
        return held.then(() => answer(input, init));
      }
      return answer(input, init);
    });
    render(
      <HashPathProvider>
        <App />
      </HashPathProvider>,
    );

    await userEvent.click(
      await screen.findByRole('button', { name: /log out/i }),
    );
    await waitFor(() => expect(heldRead).toHaveBeenCalled());
    await act(() => new Promise((resolve) => setTimeout(resolve, 50)));

    // Neither the sign-in, which would not stay, nor a screen nobody asked for.
    expect(screen.queryByTestId('login-screen')).not.toBeInTheDocument();
    expect(screen.queryByTestId('dashboard')).not.toBeInTheDocument();

    letThrough();
    expect(await screen.findByTestId('login-screen')).toBeInTheDocument();
  });

  it('posts to /auth/logout when the logout control is used', async () => {
    // Arrange
    const fetchMock = createFetchMock(identityWith());
    globalThis.fetch = fetchMock;
    render(
      <PathProvider path="/">
        <App />
      </PathProvider>,
    );
    await waitFor(() =>
      expect(
        screen.getByRole('button', { name: /log out/i }),
      ).toBeInTheDocument(),
    );

    // Act
    await userEvent.click(screen.getByRole('button', { name: /log out/i }));

    // Assert
    await waitFor(() => {
      const logoutCall = fetchMock.mock.calls.find(([url]) =>
        String(url).includes('/auth/logout'),
      );
      expect(logoutCall).toBeDefined();
      expect((logoutCall?.[1] as RequestInit).method).toBe('POST');
    });
  });
});
