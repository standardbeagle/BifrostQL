import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react-swc';
import os from 'node:os';

// The dev server proxies both the GraphQL endpoint and the chat SSE endpoints
// to a running BifrostQL host so the SPA stays same-origin (cookies included).
// Override the host with BIFROST_URL, e.g.:
//   BIFROST_URL=http://localhost:5000 pnpm --dir examples/chat dev
const bifrostUrl = process.env.BIFROST_URL ?? 'http://localhost:5077';

export default defineConfig({
  plugins: [react()],
  resolve: {
    // The linked @bifrostql/react develops on React 19, this app stays on 18:
    // one React for both.
    dedupe: ['react', 'react-dom'],
  },
  server: {
    proxy: {
      '/graphql': { target: bifrostUrl, changeOrigin: true },
      '/_chat': { target: bifrostUrl, changeOrigin: true },
    },
  },
  test: {
    // One worker per booked core under fleet-run (FLEET_RUN_CORES), else at most 8:
    // vitest's default of one per host CPU overruns a shared runner.
    maxWorkers:
      Number(process.env.FLEET_RUN_CORES) ||
      Math.max(1, Math.min(8, os.availableParallelism())),
    environment: 'node',
    include: ['src/**/*.test.ts'],
  },
});
