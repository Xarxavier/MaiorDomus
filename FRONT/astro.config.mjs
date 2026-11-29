// @ts-check
import { defineConfig } from 'astro/config';

// Static site served by the .NET Host from the same origin as the API.
export default defineConfig({
  output: 'static',
  trailingSlash: 'never',
  build: {
    format: 'file',
  },
  vite: {
    server: {
      // In development the Host runs separately; proxy API calls to it.
      proxy: {
        '/api': {
          target: 'http://localhost:5180',
          changeOrigin: false,
        },
      },
    },
  },
});
