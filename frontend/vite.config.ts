import { defineConfig } from 'vitest/config'
import { fileURLToPath } from 'node:url'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

const api = 'http://127.0.0.1:5080'
export default defineConfig({
  base: '/app/',
  plugins: [react(), tailwindcss()],
  resolve: { alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) } },
  server: { cors: false, proxy: { '/api': api, '/developer': api, '/swagger': api } },
  build: { assetsInlineLimit: 0 },
  test: { environment: 'jsdom' },
})
