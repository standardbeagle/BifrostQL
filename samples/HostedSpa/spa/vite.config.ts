/// <reference types="vitest/config" />
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react-swc';
import os from 'node:os';

// Build output goes straight into the ASP.NET host's wwwroot so the sample runs
// with a single `dotnet run`. `dev` proxies /graphql and /_app-metadata to the
// host on port 5000.
export default defineConfig({
  plugins: [react()],
  resolve: {
    // The linked @bifrostql packages develop on React 19, this app stays on 18:
    // one React, and one React Query built on it, for the app and the packages.
    dedupe: ['react', 'react-dom', '@tanstack/react-query'],
  },
  build: {
    outDir: '../wwwroot',
    emptyOutDir: true,
    rollupOptions: {
      output: {
        entryFileNames: 'assets/index.js',
        chunkFileNames: 'assets/[name].js',
        assetFileNames: 'assets/[name][extname]',
      },
    },
  },
  server: {
    proxy: {
      '/graphql': 'http://localhost:5000',
      '/_app-metadata': 'http://localhost:5000',
      '/auth': 'http://localhost:5000',
    },
  },
  test: {
    // One worker per booked core under fleet-run (FLEET_RUN_CORES), else at most 8:
    // vitest's default of one per host CPU overruns a shared runner.
    maxWorkers:
      Number(process.env.FLEET_RUN_CORES) ||
      Math.max(1, Math.min(8, os.availableParallelism())),
    environment: 'jsdom',
    // Node 25+ defines its own global localStorage, undefined without --localstorage-file,
    // and jsdom's window.localStorage is not copied over an existing global.
    execArgv: ['--no-experimental-webstorage'],
    globals: true,
    setupFiles: ['./src/test-setup.ts'],
    // Parallel jsdom workers on a busy machine can stretch a userEvent-heavy
    // test body past vitest's 5 s default; that kill reports "timed out", not
    // a real assertion failure. Must stay above the asyncUtilTimeout set in
    // src/test-setup.ts so waitFor errors surface with their DOM dump.
    testTimeout: 20000,
  },
});
