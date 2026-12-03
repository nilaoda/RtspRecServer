import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App'
import { ThemeProvider } from '@/components/theme-provider'

if ('serviceWorker' in navigator) {
  window.addEventListener('load', () => {
    // 构建版本变化时注册 URL 随之变化，触发 Service Worker 更新并清理旧缓存
    navigator.serviceWorker.register(`/sw.js?v=${encodeURIComponent(__APP_BUILD_VERSION__)}`)
  })
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <ThemeProvider defaultTheme="system" storageKey="vite-ui-theme">
      <App />
    </ThemeProvider>
  </StrictMode>,
)
