import { resolve } from 'node:path';
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// One dev server, two windows: the kernel and the Interop Router are separate
// long-lived hidden windows in the production container, so they are separate
// PAGES here (each with its own bus identity) — but spinning up two Vite servers
// for two tiny infra UIs would be pure ceremony.
export default defineConfig({
  plugins: [react()],
  server: {
    port: 5175,
    strictPort: true,
  },
  build: {
    rollupOptions: {
      input: {
        index: resolve(import.meta.dirname, 'index.html'),
        kernel: resolve(import.meta.dirname, 'kernel.html'),
        router: resolve(import.meta.dirname, 'router.html'),
      },
    },
  },
});
