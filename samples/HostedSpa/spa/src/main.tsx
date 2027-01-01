import React from 'react';
import ReactDOM from 'react-dom/client';
import App from './App';
import { HashPathProvider } from './common/hash-path-provider';

// The Membership Manager SPA is served by the BifrostQL host (see
// samples/HostedSpa/Program.cs). The GraphQL endpoint, app-metadata overlay,
// and auth session are all same-origin siblings of this SPA.
ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    <HashPathProvider>
      <App />
    </HashPathProvider>
  </React.StrictMode>,
);
