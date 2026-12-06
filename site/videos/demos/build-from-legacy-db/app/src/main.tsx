import { createRoot } from 'react-dom/client';
import { BifrostProvider } from '@bifrostql/react';
import { App } from './App';

// The whole data layer: one provider pointed at the BifrostQL host.
createRoot(document.getElementById('root')!).render(
  <BifrostProvider config={{ endpoint: '/graphql' }}>
    <App />
  </BifrostProvider>,
);
