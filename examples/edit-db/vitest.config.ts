import { defineConfig } from 'vitest/config';
import path from 'node:path';
import os from 'node:os';

export default defineConfig({
  resolve: {
    // The statewalk kit in tools/ sits outside this package, where pnpm has no node_modules: resolve its
    // React, Testing Library and Vitest from this package, so the kit and the hooks share one React.
    dedupe: ['react', 'react-dom', '@testing-library/react', '@testing-library/dom', 'vitest'],
    alias: {
      '@': path.resolve(__dirname, './src'),
    },
  },
  test: {
    // One worker per booked core under fleet-run (FLEET_RUN_CORES), else at most 8:
    // vitest's default of one per host CPU overruns a shared runner.
    maxWorkers:
      Number(process.env.FLEET_RUN_CORES) ||
      Math.max(1, Math.min(8, os.availableParallelism())),
    environment: 'jsdom',
    globals: true,
    // models/ holds the statewalk lifecycle models and their drivers (outside src, so the build's
    // type check never sees the vendored kit in tools/).
    include: ['src/**/*.test.{ts,tsx}', 'models/**/*.test.{ts,tsx}'],
    // Node 25+ defines its own global localStorage, which is undefined without
    // --localstorage-file. jsdom's window.localStorage is not copied over a global
    // that already exists, so every storage test saw undefined on Node 26.
    execArgv: ['--no-experimental-webstorage'],
    setupFiles: ['./src/test-setup.ts'],
    // A hang detector, not a speed check: under machine load a jsdom test body
    // can run 10x slower than on an idle box. Stays above the asyncUtilTimeout
    // in src/test-setup.ts so waitFor failures surface with their DOM dump.
    testTimeout: 20000,
  },
});
