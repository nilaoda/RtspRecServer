import { useEffect, useState, type ComponentType } from 'react'
import { Link, useLocation } from 'react-router-dom'
import {
  Activity,
  ArrowUpCircle,
  CalendarDays,
  Clock,
  HardDrive,
  LayoutGrid,
  ListChecks,
  Menu as MenuIcon,
  MonitorPlay,
  PanelLeftClose,
  PanelLeftOpen,
  Radar,
  ScrollText,
  Settings,
  Sparkles,
  Tv,
  User,
  Video,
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
  SheetContent,
  SheetDescription,
  SheetTitle,
  SheetTrigger,
} from '@/components/ui/sheet'

type NavItem = {
  key: string
  label: string
  path: string
  icon: ComponentType<{ className?: string; strokeWidth?: number }>
}

const navGroups: { label: string; items: NavItem[] }[] = [
  {
    label: '录制',
    items: [
      { key: 'overview', label: '录制概览', path: '/', icon: LayoutGrid },
      { key: 'tasks', label: '任务管理', path: '/tasks', icon: ListChecks },
      { key: 'timers', label: '定时规则', path: '/timers', icon: Clock },
      { key: 'autorec', label: '自动录制', path: '/autorec', icon: Sparkles },
    ],
  },
  {
    label: '频道与媒体',
    items: [
      { key: 'channels', label: '频道配置', path: '/channels', icon: Tv },
      { key: 'multicast-scan', label: '组播扫描', path: '/multicast-scan', icon: Radar },
      { key: 'epg', label: '节目表', path: '/epg', icon: CalendarDays },
      { key: 'player', label: '播放器', path: '/player', icon: MonitorPlay },
      { key: 'recordings', label: '录像管理', path: '/recordings', icon: Video },
    ],
  },
  {
    label: '系统',
    items: [
      { key: 'logs', label: '运行日志', path: '/logs', icon: ScrollText },
      { key: 'settings', label: '应用配置', path: '/settings', icon: Settings },
    ],
  },
]

const navItems = navGroups.flatMap(group => group.items)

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

const isPathActive = (path: string, pathname: string) => {
  if (path === '/') {
    return ['/', '/overview', '/overview/'].includes(pathname)
  }
  return pathname === path || pathname.startsWith(`${path}/`)
}

const pad = (value: number) => String(value).padStart(2, '0')

// 仅时钟订阅每秒 tick，避免整个 LayoutShell 及路由页面每秒重渲染
const TopbarClock = () => {
  const now = useNow()
  return (
    <span
      className="whitespace-nowrap text-xs tabular-nums text-muted-foreground"
      title={`服务器时间 ${formatDateTime(now)}`}
    >
      {pad(now.getHours())}:{pad(now.getMinutes())}
    </span>
  )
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
      className="inline-flex shrink-0 items-center gap-0.5 rounded-full border border-primary/25 bg-primary/10 px-1.5 py-0.5 text-[10px] font-medium text-primary transition-colors hover:bg-primary/15"
    >
      <ArrowUpCircle className="h-3 w-3" />
      可更新
    </a>
  )
}

const Brand = ({ siteName, collapsed = false }: { siteName: string; collapsed?: boolean }) => (
  <div
    className={cn(
      'flex h-20 shrink-0 items-center',
      collapsed ? 'justify-center px-0' : 'gap-3 px-6',
    )}
    title={collapsed ? siteName : undefined}
  >
    <div className="grid h-8 w-8 shrink-0 place-items-center rounded-[10px] bg-primary text-primary-foreground">
      <Activity className="h-[18px] w-[18px]" strokeWidth={2.5} aria-hidden="true" />
    </div>
    {!collapsed && (
      <span className="min-w-0 truncate text-[18px] font-bold tracking-tight text-sidebar-foreground">
        {siteName}
      </span>
    )}
  </div>
)

type SidebarNavProps = {
  pathname: string
  collapsed: boolean
  onNavigate?: () => void
}

const SidebarNav = ({ pathname, collapsed, onNavigate }: SidebarNavProps) => (
  <nav
    aria-label="主导航"
    className={cn('min-h-0 flex-1 overflow-y-auto', collapsed ? 'px-2 pb-3 pt-2' : 'px-4 pb-3 pt-4')}
  >
    {navGroups.map((group, groupIndex) => (
      <div
        key={group.label}
        className={cn(
          groupIndex > 0 && 'mt-6',
          collapsed && groupIndex > 0 && 'mt-3 border-t border-border/80 pt-3',
        )}
      >
        {!collapsed && (
          <div className="px-2 pb-2 text-[11px] font-medium tracking-wide text-muted-foreground">
            {group.label}
          </div>
        )}
        <div className="flex flex-col gap-0.5">
          {group.items.map((item) => {
            const active = isPathActive(item.path, pathname)
            const link = (
              <Link
                key={item.key}
                to={item.path}
                onClick={onNavigate}
                aria-current={active ? 'page' : undefined}
                aria-label={collapsed ? item.label : undefined}
                className={cn(
                  'flex h-[38px] items-center rounded-lg text-[13.5px] transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/40',
                  collapsed ? 'justify-center px-0' : 'gap-3 px-3',
                  active
                    ? 'bg-secondary font-medium text-primary'
                    : 'text-foreground/75 hover:bg-accent hover:text-foreground',
                )}
              >
                <item.icon
                  className={cn(
                    'h-[17px] w-[17px] shrink-0',
                    active ? 'text-primary' : 'text-muted-foreground',
                  )}
                  strokeWidth={1.8}
                />
                {!collapsed && <span className="truncate">{item.label}</span>}
              </Link>
            )
            return collapsed ? (
              <Tooltip key={item.key}>
                <TooltipTrigger asChild>{link}</TooltipTrigger>
                <TooltipContent side="right" sideOffset={8}>
                  {item.label}
                </TooltipContent>
              </Tooltip>
            ) : (
              link
            )
          })}
        </div>
      </div>
    ))}
  </nav>
)

type SidebarFooterProps = {
  collapsed: boolean
  diskLoaded: boolean
  diskFree: string
  diskTotal: string
  diskUsed: string
  usedPercent: number
  freePercent: number
  user: string
  version?: string
  updateAvailable?: boolean
  latestVersion?: string | null
  onExpand: () => void
}

const SidebarFooter = ({
  collapsed,
  diskLoaded,
  diskFree,
  diskTotal,
  diskUsed,
  usedPercent,
  freePercent,
  user,
  version,
  updateAvailable,
  latestVersion,
  onExpand,
}: SidebarFooterProps) => {
  const storageRingColor = usedPercent >= 98
    ? 'text-destructive'
    : usedPercent >= 70
      ? 'text-warning'
      : 'text-success'
  const storageRingOffset = STORAGE_RING_CIRCUMFERENCE * (1 - usedPercent / 100)

  if (collapsed) {
    return (
      <div className="flex justify-center border-t border-border px-2 py-3">
        <Tooltip>
          <TooltipTrigger asChild>
            <button
              type="button"
              className="relative grid h-10 w-10 place-items-center rounded-full outline-none transition-colors hover:bg-accent focus-visible:ring-2 focus-visible:ring-ring/50"
              aria-label={`磁盘占用 ${Math.round(usedPercent)}%，剩余 ${diskFree} / 共 ${diskTotal}；点击展开侧边栏`}
              onClick={onExpand}
            >
              <svg viewBox="0 0 36 36" className="h-10 w-10 -rotate-90" aria-hidden="true">
                <circle
                  cx="18"
                  cy="18"
                  r={STORAGE_RING_RADIUS}
                  fill="none"
                  stroke="currentColor"
                  strokeWidth="3"
                  className="text-track"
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
                  className={diskLoaded ? storageRingColor : 'text-muted-foreground'}
                />
              </svg>
              <span className="absolute text-[9px] font-medium tabular-nums text-foreground/80">
                {diskLoaded ? `${Math.round(usedPercent)}%` : '—'}
              </span>
            </button>
          </TooltipTrigger>
          <TooltipContent side="right" align="center" sideOffset={8} className="space-y-1 text-xs">
            {diskLoaded ? (
              <>
                <div className="font-medium">磁盘占用</div>
                <div>已用 {diskUsed} / 共 {diskTotal}</div>
                <div>剩余 {diskFree}</div>
                <div className="text-muted-foreground">占用 {usedPercent.toFixed(1)}%</div>
                <div className="text-muted-foreground">用户 {user}{version ? ` · v${version}` : ''}</div>
                <div className="text-muted-foreground">点击展开侧边栏</div>
              </>
            ) : (
              <div>正在加载磁盘信息…</div>
            )}
          </TooltipContent>
        </Tooltip>
      </div>
    )
  }

  return (
    <div className="border-t border-border px-4 py-4">
      <div className="flex items-center gap-2 text-[13px] font-medium text-foreground/80">
        <HardDrive className="h-4 w-4 text-muted-foreground" />
        存储空间
      </div>
      <div
        className="mt-2.5 h-1 w-full overflow-hidden rounded-full bg-track"
        role="progressbar"
        aria-label="磁盘占用比例"
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={diskLoaded ? Math.round(usedPercent) : 0}
        aria-valuetext={`已用 ${usedPercent.toFixed(1)}%，剩余 ${freePercent.toFixed(1)}%`}
      >
        <div
          className={cn(
            'h-full rounded-full transition-[width] duration-300 motion-reduce:transition-none',
            usedPercent >= 98
              ? 'bg-destructive'
              : usedPercent >= 70
                ? 'bg-[#D89B3A] dark:bg-[#D9A441]'
                : 'bg-success',
          )}
          style={{ width: `${diskLoaded ? Math.min(100, Math.max(0, usedPercent)) : 0}%` }}
        />
      </div>
      <div className="mt-2 whitespace-nowrap text-xs tabular-nums text-muted-foreground">
        剩余 {diskFree} / {diskTotal}
      </div>
      <div className="mt-3 flex min-w-0 items-center justify-between gap-2 text-[11px] text-muted-foreground/85">
        <span className="flex min-w-0 items-center gap-1.5" title="当前用户">
          <User className="h-3 w-3 shrink-0" />
          <span className="truncate">{user}</span>
        </span>
        <span className="flex shrink-0 items-center gap-1.5">
          {version && <span className="tabular-nums">v{version}</span>}
          <UpdateBadge available={updateAvailable} latestVersion={latestVersion} />
        </span>
      </div>
    </div>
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
  const freePercent = totalBytes > 0 ? Math.min(100, Math.max(0, (freeBytes / totalBytes) * 100)) : 0
  const diskUsed = systemStatus ? formatBytes(usedBytes) : '--'
  const user = systemStatus?.currentUser ?? '--'
  const siteName = appConfig?.siteName?.trim() || 'RTSP Hub'
  const updateAvailable = systemStatus?.updateAvailable
  const latestVersion = systemStatus?.latestVersion
  const [sidebarCollapsed, setSidebarCollapsed] = useState(readSidebarCollapsed)
  const [mobileOpen, setMobileOpen] = useState(false)

  useEffect(() => {
    try {
      window.localStorage.setItem(SIDEBAR_COLLAPSED_KEY, sidebarCollapsed ? '1' : '0')
    } catch {
      // 本地存储不可用时仅本次会话生效
    }
  }, [sidebarCollapsed])

  const isActive = (path: string) => isPathActive(path, location.pathname)
  const currentItem = navItems.find(item => isActive(item.path))
  const currentTitle = currentItem?.label || 'RTSP Playback Hub'
  const currentGroup = navGroups.find(group => group.items.some(item => item.key === currentItem?.key))?.label

  // 浏览器标签页与 iOS 主屏标题跟随站点名称
  useEffect(() => {
    document.title = `${siteName} · ${currentTitle}`
    document.querySelector('meta[name="apple-mobile-web-app-title"]')?.setAttribute('content', siteName)
  }, [siteName, currentTitle])

  const storageProps: SidebarFooterProps = {
    collapsed: sidebarCollapsed,
    diskLoaded: Boolean(systemStatus),
    diskFree,
    diskTotal,
    diskUsed,
    usedPercent,
    freePercent,
    user,
    version: systemStatus?.version,
    updateAvailable,
    latestVersion,
    onExpand: () => setSidebarCollapsed(false),
  }

  return (
    <div className="flex h-dvh flex-col overflow-hidden bg-background lg:flex-row">
      {/* Desktop Sidebar */}
      <aside
        className={cn(
          'hidden shrink-0 flex-col border-r border-border bg-sidebar transition-[width] duration-200 motion-reduce:transition-none lg:flex',
          sidebarCollapsed ? 'w-16' : 'w-[216px]',
        )}
      >
        <TooltipProvider delayDuration={150}>
          <Brand siteName={siteName} collapsed={sidebarCollapsed} />
          <SidebarNav pathname={location.pathname} collapsed={sidebarCollapsed} />
          <SidebarFooter {...storageProps} />
        </TooltipProvider>
      </aside>

      {/* Main Content */}
      <main className="relative flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden bg-background">
        <header className="flex h-14 shrink-0 items-center justify-between gap-3 border-b border-border bg-background px-3 sm:px-4 lg:px-6 xl:px-8">
          <div className="flex min-w-0 items-center gap-1.5 sm:gap-2">
            <Sheet open={mobileOpen} onOpenChange={setMobileOpen}>
              <SheetTrigger asChild>
                <Button
                  variant="ghost"
                  size="icon"
                  className="h-8 w-8 shrink-0 lg:hidden"
                  aria-label="打开导航菜单"
                >
                  <MenuIcon className="h-[18px] w-[18px]" />
                </Button>
              </SheetTrigger>
              <SheetContent
                side="left"
                className="flex w-[264px] max-w-[84vw] flex-col gap-0 border-r border-border bg-sidebar p-0 text-sidebar-foreground"
              >
                <SheetTitle className="sr-only">导航菜单</SheetTitle>
                <SheetDescription className="sr-only">切换 RTSP Hub 功能页面</SheetDescription>
                <Brand siteName={siteName} />
                <SidebarNav
                  pathname={location.pathname}
                  collapsed={false}
                  onNavigate={() => setMobileOpen(false)}
                />
                <SidebarFooter {...storageProps} collapsed={false} />
              </SheetContent>
            </Sheet>
            <Button
              variant="ghost"
              size="icon"
              className="hidden h-8 w-8 shrink-0 text-muted-foreground lg:inline-flex"
              onClick={() => setSidebarCollapsed(value => !value)}
              aria-label={sidebarCollapsed ? '展开侧边栏' : '收起侧边栏'}
              title={sidebarCollapsed ? '展开侧边栏' : '收起侧边栏'}
            >
              {sidebarCollapsed
                ? <PanelLeftOpen className="h-4 w-4" />
                : <PanelLeftClose className="h-4 w-4" />}
            </Button>
            <nav aria-label="当前位置" className="flex min-w-0 items-center gap-1.5 text-[13px] sm:gap-2">
              {currentGroup && (
                <>
                  <span className="hidden truncate text-muted-foreground sm:inline">{currentGroup}</span>
                  <span className="hidden text-muted-foreground/50 sm:inline" aria-hidden="true">/</span>
                </>
              )}
              <span className="truncate font-medium text-foreground">{currentTitle}</span>
            </nav>
          </div>
          <div className="flex shrink-0 items-center gap-2 sm:gap-3">
            <ServerConnectionIndicator />
            <TopbarClock />
            <ModeToggle />
          </div>
        </header>
        <div className="min-h-0 flex-1 overflow-auto p-4 [scrollbar-gutter:stable] sm:px-5 lg:p-6 xl:px-8">
          <div className={cn('mx-auto w-full max-w-[1600px]', ['/channels', '/tasks', '/recordings'].includes(location.pathname) && 'lg:h-full')}>
            <AppRoutes />
          </div>
        </div>
        {isActive('/tasks') && <TaskErrorLogPanel />}
      </main>
    </div>
  )
}

export default LayoutShell
