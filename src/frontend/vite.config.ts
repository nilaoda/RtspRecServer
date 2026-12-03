import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import path from 'path'

// 每次构建生成唯一版本号；CI 可通过 BUILD_VERSION 覆盖
const buildVersion = process.env.BUILD_VERSION ?? new Date().toISOString()

export default defineConfig({
  define: {
    __APP_BUILD_VERSION__: JSON.stringify(buildVersion),
  },
  plugins: [react()],
  base: '/',
  resolve: {
    alias: {
      "@": path.resolve(__dirname, "./src"),
    },
  },
  server: {
    host: true,
    proxy: {
      '/api': { target: 'http://localhost:8080', changeOrigin: true },
      '/ws': { target: 'ws://localhost:8080', ws: true },
    },
  },
  build: {
    outDir: path.resolve(__dirname, '../backend/Server/wwwroot'),
    emptyOutDir: true,
    assetsDir: 'assets',
  },
})
