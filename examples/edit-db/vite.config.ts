import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react-swc'
import path from 'node:path';
import dts from 'vite-plugin-dts';
import tailwindcss from '@tailwindcss/vite';

// https://vitejs.dev/config/
export default defineConfig(({ mode }) => ({
  plugins: [tailwindcss(), react(), dts({
    insertTypesEntry: true,
    // Declarations are the published API: tests, perf harnesses and stories are not
    // part of it, and the stories' inferred Storybook types cannot be emitted portably.
    exclude: ['src/**/*.test.ts', 'src/**/*.test.tsx', 'src/**/*.stories.tsx', 'src/test-setup.ts'],
  })],
  resolve: {
    alias: {
      '@': path.resolve(__dirname, './src'),
    },
  },
  define: {
    'import.meta.NODE_ENV': '"production"' //Hack for crazy output from react
  },
  build: {
    minify: mode === 'production',
    sourcemap: mode !== 'production',
    lib: {
      entry: path.resolve(__dirname, 'src/index.ts'),
      name: 'editor',
      formats: ['es', 'umd'],
      fileName: (format) => `editor.${format}.${( format ==='umd' ? "c" : "")}js`,
    },
    rollupOptions: {
      // react and react-dom are peerDependencies: the consumer supplies the one React
      // instance (a second copy breaks hooks), and both in-repo consumers
      // (examples/host-edit-db, src/BifrostQL.UI/frontend) declare them. @tanstack/react-query
      // is both a dependency and a peer, so the consumer's QueryClient is the one in context.
      // @bifrostql/react (the data layer) is a regular dependency and external, so a consumer
      // that also uses it gets one copy and one BifrostContext.
      // The other externalized packages are regular `dependencies`: any real installer
      // (npm/pnpm) pulls them in transitively, and the bundled dist file lives inside this
      // package's directory tree, so Node's node_modules walk-up resolves them even though no
      // consumer declares them. Bundling them instead would duplicate ~240KB (radix-ui +
      // lucide-react + react-table + react-form) into every consumer bundle for no benefit.
      external: [
        // The router is external like @bifrostql/react: a host that routes with it too shares one copy
        // and one context, which the editor's joined PathProvider needs.
        '@standardbeagle/virtual-router',
        'react',
        'react-dom',
        'react/jsx-runtime',
        'react/jsx-dev-runtime',
        '@tanstack/react-query',
        '@bifrostql/react',
        '@tanstack/react-table',
        '@tanstack/react-form',
        'lucide-react',
        'radix-ui',
        // pdf.js (~1 MB) loads only when a PDF is opened (a dynamic import in PdfView); kept
        // external so the consumer's bundler splits it out instead of the UMD build inlining it.
        'pdfjs-dist',
      ],
      output: {
        exports: 'named',
        globals: {
          react: 'React',
          'react-dom': 'ReactDOM',
          '@tanstack/react-query': 'ReactQuery',
          '@bifrostql/react': 'BifrostReact',
          '@tanstack/react-table': 'ReactTable',
          '@tanstack/react-form': 'ReactForm',
          'lucide-react': 'LucideReact',
          'radix-ui': 'RadixUI',
          'pdfjs-dist': 'pdfjsLib',
        },
      },
    },
  }
}))
