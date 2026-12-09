import { defineConfig } from 'vitest/config';
import os from 'node:os';

export default defineConfig({
  test: {
    // One worker per booked core under fleet-run (FLEET_RUN_CORES), else at most 8:
    // vitest's default of one per host CPU overruns a shared runner.
    maxWorkers:
      Number(process.env.FLEET_RUN_CORES) ||
      Math.max(1, Math.min(8, os.availableParallelism())),
    globals: true,
    environment: 'node',
    // The barrel has no runtime exports (types only), so the contract test in
    // src/index.test.ts asserts the re-export shape at the type level. Enabling
    // typecheck makes `expectTypeOf` assertions fail the run on a missing or
    // renamed export rather than silently passing.
    typecheck: {
      enabled: true,
      tsconfig: './tsconfig.test.json',
      include: ['src/**/*.test.ts'],
    },
    coverage: {
      provider: 'v8',
      reporter: ['text', 'lcov', 'json-summary'],
      include: ['src/**/*.ts'],
      exclude: ['src/**/*.test.ts'],
    },
  },
});
