// The take's ports over the app's own vite.config.ts, which is the page's and
// stays as it is on screen: there the host listens on 5000.
import { mergeConfig } from 'vite';
import app from './vite.config.ts';

const host = process.env.BIFROST_HOST;

export default mergeConfig(app, {
  clearScreen: false,
  server: { proxy: { '/graphql': host, '/_upload': host, '/_blob': host } },
  // All of them up front: the app starts empty, and a dependency found later reloads the page.
  optimizeDeps: {
    include: ['react', 'react-dom', 'react-dom/client', 'react/jsx-runtime', 'react/jsx-dev-runtime', '@tanstack/react-query', '@bifrostql/react'],
  },
});
