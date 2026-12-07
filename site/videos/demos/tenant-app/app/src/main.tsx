import { createRoot } from 'react-dom/client';
import { BifrostProvider } from '@bifrostql/react';
import { App } from './App';

// The whole data layer: one provider pointed at the BifrostQL host, sending
// the signed-in user's token. In the film the screen opens as one of two
// people (?as=ana or ?as=ben) whose tokens are handed in at build time
// (VITE_FIELDSTONE_TOKENS); a real app gets its token from its login.
const tokens = JSON.parse((import.meta.env.VITE_FIELDSTONE_TOKENS as string | undefined) ?? '{}') as Record<string, string>;
const as = new URLSearchParams(location.search).get('as') ?? '';
const token = tokens[as] ?? null;

createRoot(document.getElementById('root')!).render(
  <BifrostProvider config={{ endpoint: '/graphql', getToken: () => token }}>
    <App token={token} />
  </BifrostProvider>,
);
