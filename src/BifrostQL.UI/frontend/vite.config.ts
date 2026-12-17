/// <reference types="vitest/config" />
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react-swc';
import path from 'node:path';
import fs from 'node:fs';
import os from 'node:os';

// SPA build version, surfaced to the app via __APP_VERSION__ so the About page
// can flag a stale SPA. The SPA ships inside the desktop host (wwwroot), so it
// carries the host's version: <Version> in BifrostQL.UI.csproj is the one source.
// package.json's version is a private workspace placeholder and never shipped.
const csproj = fs.readFileSync(path.resolve(__dirname, '../BifrostQL.UI.csproj'), 'utf8');
const pkgVersion = /<Version>\s*([^<\s]+)\s*<\/Version>/.exec(csproj)?.[1];
if (!pkgVersion) throw new Error('vite.config: no <Version> in BifrostQL.UI.csproj');

// Workspace root (two levels above frontend/)
const workspaceRoot = path.resolve(__dirname, '../../..');
const editDbDist = path.resolve(workspaceRoot, 'examples/edit-db/dist');

/**
 * Vite plugin that watches a workspace library's dist/ directory and
 * triggers a full page reload when the library rebuilds. This is the
 * standard monorepo pattern: the library runs `vite build --watch`
 * and the consuming app picks up the rebuilt files.
 */
function watchWorkspaceLib(distDir: string) {
  return {
    name: 'watch-workspace-lib',
    configureServer(server: { watcher: fs.FSWatcher; ws: { send: (msg: { type: string }) => void } }) {
      // Watch the library's dist directory for changes
      server.watcher.add(distDir);
      server.watcher.on('change', (changedPath: string) => {
        if (changedPath.startsWith(distDir)) {
          // Invalidate the module graph and send full reload
          server.ws.send({ type: 'full-reload' });
        }
      });
    },
  };
}

export default defineConfig({
  define: {
    __APP_VERSION__: JSON.stringify(pkgVersion),
  },
  plugins: [react(), watchWorkspaceLib(editDbDist)],
  resolve: {
    // The statewalk kit in tools/ (the hook models) sits outside this package, where pnpm has no
    // node_modules: resolve its Testing Library and Vitest from here too, with the same React.
    dedupe: ['react', 'react-dom', '@tanstack/react-query', '@testing-library/react', '@testing-library/dom', 'vitest'],
  },
  optimizeDeps: {
    // Don't pre-bundle the workspace library so vite serves the actual
    // dist/ files and picks up changes from the watch build.
    exclude: ['@standardbeagle/edit-db'],
  },
  build: {
    outDir: path.resolve(__dirname, '../wwwroot'),
    emptyOutDir: true,
    rollupOptions: {
      output: {
        manualChunks(id) {
          const normalized = id.split(path.sep).join('/');
          if (normalized.includes('/examples/edit-db/')) return 'edit-db';
          if (normalized.includes('/node_modules/')) return 'vendor';
        },
      },
    },
  },
  test: {
    // One worker per booked core under fleet-run (FLEET_RUN_CORES), else at most 8:
    // vitest's default of one per host CPU overruns a shared runner.
    maxWorkers:
      Number(process.env.FLEET_RUN_CORES) ||
      Math.max(1, Math.min(8, os.availableParallelism())),
    // Node 25+ defines its own global localStorage, undefined without --localstorage-file,
    // and jsdom's window.localStorage is not copied over an existing global.
    execArgv: ['--no-experimental-webstorage'],
    setupFiles: ['./src/test-setup.ts'],
    // Builds the workspace packages the app imports when one is missing or older
    // than its sources: `vitest run` resolves them to their dist/.
    globalSetup: ['./vitest.global-setup.ts'],
    // Vitest replaces every CSS import with '' unless it matches here. Let only
    // explicit `?raw` CSS imports through, so a test can read a stylesheet's text
    // (EditorHeader.test.tsx) while App's plain `import './app.css'` stays stripped.
    css: { include: [/\.css\?raw$/] },
    // A hang detector, not a speed check: under machine load a jsdom test body
    // can run 10x slower than on an idle box. Stays above the asyncUtilTimeout
    // in src/test-setup.ts so waitFor failures surface with their DOM dump.
    testTimeout: 20000,
  },
  server: {
    fs: {
      // Allow serving files from workspace root (needed for /@fs/ paths
      // to the symlinked edit-db dist/).
      allow: [workspaceRoot],
    },
    proxy: {
      '/graphql': {
        target: 'http://localhost:5000',
        configure: (proxy) => {
          proxy.on('error', () => {});
        },
      },
      '/api': {
        target: 'http://localhost:5000',
        configure: (proxy) => {
          proxy.on('error', () => {});
        },
      },
      '/bifrost-ws': {
        target: 'ws://localhost:5000',
        ws: true,
        configure: (proxy) => {
          proxy.on('error', () => {});
        },
      },
    },
  },
});
