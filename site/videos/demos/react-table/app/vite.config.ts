import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

export default defineConfig({
  plugins: [react()],
  server: {
    proxy: {
      '/graphql': 'http://localhost:5000',
      '/_upload': 'http://localhost:5000',
      '/_blob': 'http://localhost:5000',
    },
  },
});
