import { lazy, Suspense } from 'react'
import { Navigate, Route, Routes, useLocation } from 'react-router-dom'
import { epgRoutes } from './epg'
import { EpgProvider } from './epg/context/EpgContext'
import Loading from './shared/Loading'

const OverviewPage = lazy(() => import('./overview/OverviewPage'))
const PlayerPage = lazy(() => import('./player/PlayerPage'))
const TasksPage = lazy(() => import('./tasks/TasksPage'))
const ChannelsPage = lazy(() => import('./channels/ChannelsPage'))
const MulticastScanPage = lazy(() => import('./multicast-scan/MulticastScanPage'))
const M3uImportPage = lazy(() => import('./channels/M3uImportPage'))
const RecordingsPage = lazy(() => import('./recordings/RecordingsPage'))
const TimersPage = lazy(() => import('./timers/TimersPage'))
const AutoRecPage = lazy(() => import('./autorec/AutoRecPage'))
const SettingsPage = lazy(() => import('./settings/SettingsPage'))
const LogsPage = lazy(() => import('./log-viewer/LogsPage'))

const OverviewRoute = () => (
  <Suspense fallback={<Loading tip="正在加载录制概览…" />}>
    <OverviewPage />
  </Suspense>
)

const HomeRoute = () => {
  const { search, hash } = useLocation()
  if (new URLSearchParams(search).has('task')) {
    return <Navigate to={{ pathname: '/tasks', search, hash }} replace />
  }
  return <OverviewRoute />
}

const AppRoutes = () => {
  return (
    <Suspense fallback={<Loading tip="正在加载页面…" />}>
      <Routes>
        <Route path="/" element={<HomeRoute />} />
        <Route path="/overview" element={<OverviewRoute />} />
        <Route path="/player" element={<EpgProvider><PlayerPage /></EpgProvider>} />
        <Route path="/tasks" element={<TasksPage />} />
        <Route path="/channels" element={<ChannelsPage />} />
        <Route path="/multicast-scan" element={<MulticastScanPage />} />
        <Route path="/channels/import" element={<M3uImportPage />} />
        <Route path="/recordings" element={<RecordingsPage />} />
        <Route path="/timers" element={<TimersPage />} />
        <Route path="/autorec" element={<AutoRecPage />} />
        <Route path="/logs" element={<LogsPage />} />
        <Route path="/settings" element={<SettingsPage />} />
        {epgRoutes.map((route) => (
          <Route key={route.path} path={route.path} element={route.element}>
            {route.children?.map((child) => (
              <Route key={child.path || 'index'} index={child.index} path={child.path} element={child.element} />
            ))}
          </Route>
        ))}
      </Routes>
    </Suspense>
  )
}

export default AppRoutes