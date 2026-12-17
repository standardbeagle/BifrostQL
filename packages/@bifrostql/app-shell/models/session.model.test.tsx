/* eslint-disable react-hooks/rules-of-hooks -- the kit calls each spec's hook() inside its own harness component, so a hook called there is called from a component. */
// app-shell's SessionProvider, ProtectedRoute and useAppMetadata against models/session.kdl, over a fake
// server that answers /auth/session and /_app-metadata by the bearer token getToken returns.
import { createElement, Fragment, type ReactNode } from 'react';
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BifrostProvider } from '@bifrostql/react';
import {
  defineHookDriver,
  hookModel,
} from '../../../../tools/statewalk-react-hooks/src/index.ts';
import { SessionProvider } from '../src/auth/session-provider';
import { useSession } from '../src/auth/use-session';
import { ProtectedRoute } from '../src/routing/protected-route';
import { useAppMetadata } from '../src/metadata/use-app-metadata';

vi.mock('react', async (importOriginal) =>
  (
    await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')
  ).instrumentReact(await importOriginal()),
);

const model = join(dirname(fileURLToPath(import.meta.url)), 'session.kdl');

interface Setup {
  token: string | null;
  redirects: number;
  signedOutAt: number | undefined;
}

function useApp() {
  return { session: useSession(), metadata: useAppMetadata() };
}

export const sessionDriver = defineHookDriver<
  Record<string, never>,
  ReturnType<typeof useApp>,
  Setup
>({
  name: 'app-shell-session',
  hookMachine: 'App',
  // Nothing here waits on time: run on the real clock, where the kit waits TanStack Query's
  // zero-delay notify timers out.
  fakeTimers: false,
  setup: (kit) => {
    const setup: Setup = { token: 'A', redirects: 0, signedOutAt: undefined };
    // The server: the token is the user; no token is a signed-out caller.
    // A minimal response: undici's Response reads its body over several event-loop turns, which the
    // fake timers would hold.
    const answer = (status: number, body: unknown) => ({
      status,
      ok: status >= 200 && status < 300,
      statusText: '',
      json: async () => body,
    });
    kit.stub(
      globalThis as unknown as { fetch: unknown },
      'fetch',
      async (url: string, init?: RequestInit) => {
        const auth = (init?.headers as Record<string, string> | undefined)
          ?.Authorization;
        const user = auth ? auth.replace('Bearer ', '') : null;
        if (String(url).includes('/auth/session'))
          return user
            ? answer(200, { id: user, provider: 'local', permissions: [] })
            : answer(401, null);
        if (String(url).includes('/_app-metadata'))
          return answer(200, { entities: {}, owner: user ?? 'anon' });
        return answer(200, { data: { _grants: [] } });
      },
    );
    return setup;
  },
  wrapper: ({ kit, setup }) => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    });
    return ({ children }: { children: ReactNode }) =>
      createElement(
        QueryClientProvider,
        { client },
        createElement(
          BifrostProvider,
          {
            config: {
              endpoint: 'http://models.invalid/graphql',
              getToken: () => setup.token,
            },
            queryClient: client,
          },
          createElement(
            SessionProvider,
            null,
            createElement(
              Fragment,
              null,
              children,
              createElement(
                ProtectedRoute,
                { onUnauthenticated: () => setup.redirects++ },
                createElement(kit.Probe, { name: 'protected' }),
              ),
            ),
          ),
        ),
      );
  },
  hook: () => useApp(),
  actions: {
    sign_out: ({ setup, kit, result }) => {
      setup.token = null;
      setup.signedOutAt = kit.renders('protected');
      result!.session.refresh();
    },
    sign_in_a: ({ setup, result }) => {
      setup.token = 'A';
      setup.signedOutAt = undefined;
      result!.session.refresh();
    },
    sign_in_b: ({ setup, result }) => {
      setup.token = 'B';
      setup.signedOutAt = undefined;
      result!.session.refresh();
    },
  },
  observe: ({ phase, result, setup, kit }) => {
    if (phase !== 'Mounted' || !result) return { state: phase };
    if (result.session.isLoading)
      return {
        state: 'Loading',
        fields: { error: String(result.session.error ?? '') },
      };
    const id = result.session.identity?.id;
    const owner =
      (result.metadata.data as { owner?: string } | undefined)?.owner ?? 'none';
    return {
      state: result.session.isAuthenticated ? `SignedIn${id}` : 'SignedOut',
      fields: {
        identity: id ?? 'none',
        metadataFor: owner,
        redirects: setup.redirects,
        protectedRendersWhileSignedOut:
          setup.signedOutAt === undefined
            ? 0
            : kit.renders('protected') - setup.signedOutAt,
      },
    };
  },
});

hookModel(sessionDriver, { model });
