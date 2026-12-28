import { useEffect, useState } from 'react'
import { Link, useLocation } from 'react-router-dom'
import {
  LayoutDashboard,
  LayoutList,
  MonitorPlay,
  Radar,
  Tv,
  Video,
  CalendarDays,
  Sparkles,
  Settings,
  HardDrive,
  Clock,
  User,
  Menu as MenuIcon,
  Activity,
  ArrowUpCircle,
  PanelLeftClose,
  PanelLeftOpen,
  ScrollText
} from 'lucide-react'
import { useAppContext } from '../../app/context'
import { useNow } from '../shared/now-context'
import { formatBytes, formatDateTime } from '../shared/format'
import AppRoutes from '../routes.tsx'
import TaskErrorLogPanel from '../error-log/TaskErrorLogPanel'
import { cn } from '@/lib/utils'
import { Button } from '@/components/ui/button'
import { ModeToggle } from '@/components/mode-toggle'
import { ServerConnectionIndicator } from '@/components/server-connection-indicator'
import {
  Tooltip,
  TooltipContent,
  TooltipProvider,
  TooltipTrigger,
} from '@/components/ui/tooltip'
import {
  Sheet,
  SheetClose,
  SheetContent,
  SheetTrigger,
} from "@/components/ui/sheet"

const navItems = [
  { key: 'overview', label: '录制概览', path: '/', icon: LayoutDashboard },
  { key: 'tasks', label: '任务管理', path: '/tasks', icon: LayoutList },
  { key: 'timers', label: '定时规则', path: '/timers', icon: Clock },
  { key: 'autorec', label: '自动录制', path: '/autorec', icon: Sparkles },
  { key: 'channels', label: '频道配置', path: '/channels', icon: Tv },
  { key: 'multicast-scan', label: '组播扫描', path: '/multicast-scan', icon: Radar },
  { key: 'recordings', label: '录制管理', path: '/recordings', icon: Video },
  { key: 'epg', label: '节目表', path: '/epg', icon: CalendarDays },
  { key: 'logs', label: '运行日志', path: '/logs', icon: ScrollText },
  { key: 'player', label: '播放器', path: '/player', icon: MonitorPlay },
  { key: 'settings', label: '应用配置', path: '/settings', icon: Settings },
]

const SIDEBAR_COLLAPSED_KEY = 'rtsp_sidebar_collapsed'
const STORAGE_RING_RADIUS = 15.5
const STORAGE_RING_CIRCUMFERENCE = 2 * Math.PI * STORAGE_RING_RADIUS

const readSidebarCollapsed = () => {
  try {
    return window.localStorage.getItem(SIDEBAR_COLLAPSED_KEY) === '1'
  } catch {
    return false
  }
}

// 仅时钟订阅每秒 tick，避免整个 LayoutShell 及路由页面每秒重渲染
const SystemClock = () => {
  const now = useNow()
  return <span className="tabular-nums font-mono">{formatDateTime(now)}</span>
}

const UpdateBadge = ({ available, latestVersion }: { available?: boolean; latestVersion?: string | null }) => {
  if (!available) return null
  const latest = latestVersion?.trim()
  return (
    <a
      href="https://github.com/nilaoda/RtspRecServer/releases/latest"
      target="_blank"
      rel="noreferrer"
      title={`发现新版本${latest ? ` v${latest}` : ''}，点击查看`}
      className="inline-flex shrink-0 items-center gap-0.5 rounded-full border border-primary/30 bg-primary/10 px-1.5 py-0.5 text-[10px] font-medium text-primary transition-colors hover:bg-primary/20"
    >
      <ArrowUpCircle className="h-3 w-3" />
      可更新
    </a>
  )
}

const LayoutShell = () => {
  const { systemStatus, appConfig } = useAppContext()
  const location = useLocation()
  
  const diskFree = systemStatus ? formatBytes(systemStatus.disk.freeBytes) : '--'
  const diskTotal = systemStatus ? formatBytes(systemStatus.disk.totalBytes) : '--'
  const totalBytes = systemStatus?.disk.totalBytes ?? 0
  const freeBytes = systemStatus?.disk.freeBytes ?? 0
  const usedBytes = Math.max(0, totalBytes - freeBytes)
  const usedPercent = totalBytes > 0 ? Math.min(100, Math.max(0, (usedBytes / totalBytes) * 100)) : 0
  const diskUsed = systemStatus ? formatBytes(usedBytes) : '--'
  const storageRingColor = usedPercent >= 90
    ? 'text-red-500'
    : usedPercent >= 70
      ? 'text-amber-500'
      : 'text-emerald-500'
  const storageRingOffset = STORAGE_RING_CIRCUMFERENCE * (1 - usedPercent / 100)
  const user = systemStatus?.currentUser ?? '--'
  const siteName = appConfig?.siteName?.trim() || 'RTSP Hub'
  const updateAvailable = systemStatus?.updateAvailable
  const latestVersion = systemStatus?.latestVersion
  const [sidebarCollapsed, setSidebarCollapsed] = useState(readSidebarCollapsed)

  useEffect(() => {
    try {
      window.localStorage.setItem(SIDEBAR_COLLAPSED_KEY, sidebarCollapsed ? '1' : '0')
    } catch {
      // 本地存储不可用时仅本次会话生效
    }
  }, [sidebarCollapsed])

  // Helper to determine if a route is active
  const isActive = (path: string) => {
    if (path === '/') return ['/', '/overview', '/overview/'].includes(location.pathname)
    return location.pathname === path || location.pathname.startsWith(`${path}/`)
  }

  const currentTitle = navItems.find(item => isActive(item.path))?.label || 'RTSP Playback Hub'

  // 浏览器标签页与 iOS 主屏标题跟随站点名称
  useEffect(() => {
    document.title = `${siteName} · ${currentTitle}`
    document.querySelector('meta[name="apple-mobile-web-app-title"]')?.setAttribute('content', siteName)
  }, [siteName, currentTitle])

  return (
    <div className="flex h-dvh flex-col overflow-hidden bg-background lg:flex-row">
      {/* Mobile Sidebar */}
      <Sheet>
        <SheetTrigger asChild>
          <Button variant="outline" size="icon" className="lg:hidden absolute left-4 top-3 z-50">
            <MenuIcon className="h-4 w-4" />
          </Button>
        </SheetTrigger>
        <SheetContent side="left" className="w-64 p-0">
          <div className="flex h-14 items-center border-b px-4 gap-2">
             <Activity className="h-5 w-5 shrink-0 text-primary" />
             <div className="flex min-w-0 flex-col justify-center leading-tight">
               <span className="truncate font-bold text-lg" title={siteName}>{siteName}</span>
               <div className="flex items-center gap-1.5">
                 {systemStatus?.version && (
                   <span className="shrink-0 text-[10px] font-medium text-muted-foreground">v{systemStatus.version}</span>
                 )}
                 <UpdateBadge available={updateAvailable} latestVersion={latestVersion} />
               </div>
             </div>
          </div>
          <nav className="flex flex-col gap-1 p-4">
             {navItems.map((item) => (
                <SheetClose key={item.key} asChild>
                  <Link
                    to={item.path}
                    className={cn(
                      "flex items-center gap-3 rounded-lg px-3 py-2 transition-all hover:text-primary",
                      isActive(item.path)
                        ? "bg-secondary text-primary font-medium"
                        : "text-muted-foreground"
                    )}
                  >
                    <item.icon className="h-4 w-4" />
                    {item.label}
                  </Link>
                </SheetClose>
              ))}
          </nav>
        </SheetContent>
      </Sheet>

      {/* Desktop Sidebar */}
      <aside
        className={cn(
          'hidden shrink-0 flex-col border-r bg-card/50 transition-[width] duration-200 lg:flex',
          sidebarCollapsed ? 'w-16' : 'w-64',
        )}
      >
        <div
          className={cn('flex h-14 items-center border-b', sidebarCollapsed ? 'justify-center px-2' : 'gap-2 px-6')}
          title={sidebarCollapsed ? siteName : undefined}
        >
          <Activity className="h-6 w-6 shrink-0 text-primary" />
          {!sidebarCollapsed && (
            <div className="flex min-w-0 flex-col justify-center leading-tight">
              <span className="truncate font-bold text-lg tracking-tight" title={siteName}>{siteName}</span>
              <div className="flex items-center gap-1.5">
                {systemStatus?.version && (
                  <span className="shrink-0 text-[10px] font-medium text-muted-foreground">v{systemStatus.version}</span>
                )}
                <UpdateBadge available={updateAvailable} latestVersion={latestVersion} />
              </div>
            </div>
          )}
        </div>
        <nav className={cn('flex flex-1 flex-col gap-1 overflow-y-auto', sidebarCollapsed ? 'p-2' : 'p-4')}>
          {navItems.map((item) => (
            <Link
              key={item.key}
              to={item.path}
              title={sidebarCollapsed ? item.label : undefined}
              aria-label={sidebarCollapsed ? item.label : undefined}
              className={cn(
                "flex items-center rounded-md text-sm transition-colors hover:bg-accent hover:text-accent-foreground",
                sidebarCollapsed ? "justify-center px-0 py-2.5" : "gap-3 px-3 py-2",
                isActive(item.path)
                  ? "bg-secondary text-secondary-foreground shadow-sm font-medium"
                  : "text-muted-foreground"
              )}
            >
              <item.icon className="h-4 w-4 shrink-0" />
              {!sidebarCollapsed && item.label}
            </Link>
          ))}
        </nav>
        {sidebarCollapsed && (
          <div className="flex justify-center border-t bg-muted/20 p-3">
            <TooltipProvider delayDuration={150}>
              <Tooltip>
                <TooltipTrigger asChild>
                  <button
                    type="button"
                    className="relative grid h-10 w-10 place-items-center rounded-full outline-none focus-visible:ring-2 focus-visible:ring-ring"
                    aria-label={`磁盘占用 ${Math.round(usedPercent)}%，剩余 ${diskFree} / 共 ${diskTotal}；点击展开侧边栏`}
                    onClick={() => setSidebarCollapsed(false)}
                  >
                    <svg viewBox="0 0 36 36" className="h-10 w-10 -rotate-90" aria-hidden="true">
                      <circle
                        cx="18"
                        cy="18"
                        r={STORAGE_RING_RADIUS}
                        fill="none"
                        stroke="currentColor"
                        strokeWidth="3"
                        className="text-muted"
                      />
                      <circle
                        cx="18"
                        cy="18"
                        r={STORAGE_RING_RADIUS}
                        fill="none"
                        stroke="currentColor"
                        strokeWidth="3"
                        strokeLinecap="round"
                        strokeDasharray={STORAGE_RING_CIRCUMFERENCE}
                        strokeDashoffset={storageRingOffset}
                        className={systemStatus ? storageRingColor : 'text-muted-foreground'}
                      />
                    </svg>
                    <span className="absolute text-[9px] font-medium tabular-nums text-foreground/80">
                      {systemStatus ? `${Math.round(usedPercent)}%` : '—'}
                    </span>
                  </button>
                </TooltipTrigger>
                <TooltipContent side="right" align="center" sideOffset={8} className="space-y-1 text-xs">
                  {systemStatus ? (
                    <>
                      <div className="font-medium">磁盘占用</div>
                      <div>已用 {diskUsed} / 共 {diskTotal}</div>
                      <div>剩余 {diskFree}</div>
                      <div className="text-muted-foreground">占用 {usedPercent.toFixed(1)}%</div>
                      <div className="text-muted-foreground">点击展开侧边栏</div>
                    </>
                  ) : (
                    <div>正在加载磁盘信息…</div>
                  )}
                </TooltipContent>
              </Tooltip>
            </TooltipProvider>
          </div>
        )}
        {!sidebarCollapsed && (
          <div className="border-t p-4 space-y-3 bg-muted/20">
             <div className="flex items-center gap-2 text-xs text-muted-foreground" title="Current User">
                <User className="h-3.5 w-3.5" />
                <span className="truncate font-medium">{user}</span>
             </div>
             <div className="flex items-center gap-2 text-xs text-muted-foreground" title="Disk Usage">
                <HardDrive className="h-3.5 w-3.5" />
                <span className="truncate">{diskFree} / {diskTotal}</span>
             </div>
             <div className="flex items-center gap-2 text-xs text-muted-foreground" title="System Time">
                <Clock className="h-3.5 w-3.5" />
                <SystemClock />
             </div>
          </div>
        )}
      </aside>

      {/* Main Content */}
      <main className="flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden bg-background">
        <header className="flex h-14 items-center justify-between border-b px-4 lg:px-6 bg-background/95 backdrop-blur supports-[backdrop-filter]:bg-background/60 sticky top-0 z-10">
           <div className="ml-10 flex min-w-0 items-center gap-2 lg:ml-0">
             <Button
               variant="ghost"
               size="icon"
               className="hidden h-8 w-8 shrink-0 lg:inline-flex"
               onClick={() => setSidebarCollapsed((value) => !value)}
               aria-label={sidebarCollapsed ? '展开侧边栏' : '收起侧边栏'}
               title={sidebarCollapsed ? '展开侧边栏' : '收起侧边栏'}
             >
               {sidebarCollapsed ? <PanelLeftOpen className="h-4 w-4" /> : <PanelLeftClose className="h-4 w-4" />}
             </Button>
             <div className="flex min-w-0 flex-col justify-center leading-tight">
               <span className="truncate text-[10px] font-medium text-muted-foreground lg:hidden" title={siteName}>
                 {siteName}
               </span>
               <h1 className="truncate text-lg font-semibold md:text-xl text-foreground/90">
                 {currentTitle}
               </h1>
             </div>
           </div>
           <div className="flex items-center gap-4">
             <ServerConnectionIndicator />
             <ModeToggle />
           </div>
        </header>
        <div className="min-h-0 flex-1 overflow-auto p-4 lg:p-6">
            <div className={cn('mx-auto w-full max-w-[1600px]', location.pathname === '/channels' && 'lg:h-full')}>
              <AppRoutes />
            </div>
        </div>
        {isActive('/tasks') && <TaskErrorLogPanel />}
      </main>
    </div>
  )
}

export default LayoutShell
