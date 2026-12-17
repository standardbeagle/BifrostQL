import { configDefaults, defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react-swc';
import path from 'node:path';
import os from 'node:os';

export default defineConfig({
  plugins: [react()],
  resolve: {
    // The statewalk kit in tools/ sits outside this package, where pnpm has no node_modules: resolve its
    // React, Testing Library and Vitest from this package, so the kit and the hooks share one React.
    dedupe: [
      'react',
      'react-dom',
      '@testing-library/react',
      '@testing-library/dom',
      'vitest',
    ],
    alias: {
      '@bifrostql/react/server': path.resolve(
        __dirname,
        '../react/src/server/index.ts',
      ),
      '@bifrostql/react': path.resolve(__dirname, '../react/src/index.ts'),
      '@bifrostql/types/generated': path.resolve(
        __dirname,
        '../types/src/generated/index.ts',
      ),
      '@bifrostql/types': path.resolve(__dirname, '../types/src/index.ts'),
    },
  },
  test: {
    // models/ holds the statewalk lifecycle models, which need statewalk on PATH: `pnpm test:models`
    // (and testwalk's hook-models tiers) run them; the default run leaves them out.
    exclude: [
      ...configDefaults.exclude,
      ...(process.env.HOOK_MODELS ? [] : ['models/**']),
    ],
    // One worker per booked core under fleet-run (FLEET_RUN_CORES), else at most 8:
    // vitest's default of one per host CPU overruns a shared runner.
    maxWorkers:
      Number(process.env.FLEET_RUN_CORES) ||
      Math.max(1, Math.min(8, os.availableParallelism())),
    globals: true,
    environment: 'jsdom',
    // Node 25+ defines its own global localStorage, undefined without --localstorage-file,
    // and jsdom's window.localStorage is not copied over an existing global.
    execArgv: ['--no-experimental-webstorage'],
    setupFiles: ['./src/test-setup.ts'],
    // A hang detector, not a speed check: under machine load a jsdom test body
    // can run 10x slower than on an idle box. Stays above the asyncUtilTimeout
    // in src/test-setup.ts so waitFor failures surface with their DOM dump.
    testTimeout: 20000,
    coverage: {
      provider: 'v8',
      reporter: ['text', 'lcov', 'json-summary'],
      include: ['src/**/*.{ts,tsx}'],
      exclude: [
        'src/test-setup.ts',
        'src/vite-env.d.ts',
        'src/**/*.test.{ts,tsx}',
      ],
      thresholds: {
        branches: 80,
        functions: 80,
        lines: 80,
        statements: 80,
      },
    },
  },
});
