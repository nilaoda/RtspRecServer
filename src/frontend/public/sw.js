const BUILD_VERSION = (new URL(self.location.href).searchParams.get('v') || 'dev')
  .replace(/[^a-zA-Z0-9._-]/g, '-')
const CACHE_NAME = `rtsp-hub-${BUILD_VERSION}`
const APP_SHELL = ['/', '/index.html', '/manifest.webmanifest', '/favicon.svg']

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then(async (cache) => {
      // 单个资源失败不阻塞安装；离线时至少还能回退到已缓存的页面
      await Promise.all(APP_SHELL.map(async (path) => {
        try {
          const response = await fetch(path, { cache: 'reload' })
          if (response.ok) {
            await cache.put(path, response)
          }
        } catch {
          // 忽略单个资源失败
        }
      }))
      await self.skipWaiting()
    }),
  )
})

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(
        keys.filter((key) => key !== CACHE_NAME).map((key) => caches.delete(key)),
      ))
      .then(() => self.clients.claim()),
  )
})

self.addEventListener('fetch', (event) => {
  const request = event.request
  if (request.method !== 'GET') return

  const url = new URL(request.url)
  if (url.origin !== self.location.origin) return
  // API 与 WebSocket 不进入缓存
  if (url.pathname.startsWith('/api/') || url.pathname === '/ws') return

  // 页面导航：网络优先，失败时回退到缓存的 SPA 入口
  if (request.mode === 'navigate') {
    event.respondWith(
      fetch(request)
        .then((response) => {
          if (response.ok) {
            const copy = response.clone()
            void caches.open(CACHE_NAME).then((cache) => cache.put('/index.html', copy))
          }
          return response
        })
        .catch(async () => (await caches.match('/index.html')) ?? Response.error()),
    )
    return
  }

  // 构建产物与静态资源：缓存优先（文件名带哈希，可安全长期缓存）
  if (url.pathname.startsWith('/assets/') || APP_SHELL.includes(url.pathname)) {
    event.respondWith(
      caches.match(request).then((cached) => {
        if (cached) return cached
        return fetch(request).then((response) => {
          if (response.ok) {
            const copy = response.clone()
            void caches.open(CACHE_NAME).then((cache) => cache.put(request, copy))
          }
          return response
        })
      }),
    )
  }
})
