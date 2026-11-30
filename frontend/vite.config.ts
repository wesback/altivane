import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';

export default defineConfig({
  plugins: [react()],
  test: {
    environment: 'jsdom',
    include: ['tests/**/*.test.ts', 'tests/**/*.test.tsx', 'tests/**/*.test.mjs'],
    fileParallelism: false,
  },
  // Keep the browser Host so the API can validate it against the allowed Origin.
  server: { proxy: { '/api': { target: 'http://localhost:5080', changeOrigin: false } } },
});
