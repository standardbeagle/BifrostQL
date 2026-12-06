// Vite config for the demo's web app. The app is not a workspace package: it
// borrows Vite, the React plugin, React and TanStack Query from
// packages/@bifrostql/react (devDependencies), and imports @bifrostql/react
// from its source, the same code the npm package is built from.
// The stage copies this directory to the take's work dir and serves the copy,
// so the scripted assistant's edits never touch the committed files.
// BIFROST_REPO: the repo root; BIFROST_HOST: the BifrostQL host /graphql proxies to.
import path from 'node:path';
import {createRequire} from 'node:module';

const repo = process.env.BIFROST_REPO;
const reactPkg = path.join(repo, 'packages', '@bifrostql', 'react');
const req = createRequire(path.join(reactPkg, 'package.json'));
const {defineConfig} = await import(req.resolve('vite'));
const react = (await import(req.resolve('@vitejs/plugin-react-swc'))).default;
const dep = (name) => path.dirname(req.resolve(`${name}/package.json`));

export default defineConfig({
  root: path.dirname(new URL(import.meta.url).pathname),
  plugins: [react()],
  logLevel: 'info',
  clearScreen: false,
  resolve: {
    alias: [
      {find: /^@bifrostql\/react$/, replacement: path.join(reactPkg, 'src', 'index.ts')},
      {find: /^@bifrostql\/types$/, replacement: path.join(repo, 'packages', '@bifrostql', 'types', 'src', 'index.ts')},
      {find: /^react-dom(\/.*)?$/, replacement: dep('react-dom') + '$1'},
      {find: /^react(\/.*)?$/, replacement: dep('react') + '$1'},
      {find: /^@tanstack\/react-query$/, replacement: dep('@tanstack/react-query')},
    ],
    dedupe: ['react', 'react-dom', '@tanstack/react-query'],
  },
  server: {
    fs: {allow: [repo, path.dirname(new URL(import.meta.url).pathname)]},
    proxy: {'/graphql': {target: process.env.BIFROST_HOST, changeOrigin: true}},
  },
});
