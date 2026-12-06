import { createRoot } from 'react-dom/client';
import { BifrostProvider } from '@bifrostql/react';
import { App } from './App';

// The whole data layer: one provider pointed at the BifrostQL host, sending
// the signed-in user's token. In the film the token is handed in at build
// time (VITE_HARTWELL_TOKEN); a real app gets it from its login.
const token = import.meta.env.VITE_HARTWELL_TOKEN as string | undefined;

createRoot(document.getElementById('root')!).render(
  <BifrostProvider config={{ endpoint: '/graphql', getToken: () => token ?? null }}>
    <App />
  </BifrostProvider>,
);
