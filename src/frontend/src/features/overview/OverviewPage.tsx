import { useEffect, useMemo, useState, type ReactNode } from 'react'
import { Activity, ChevronRight, CircleAlert, HardDrive, Radio, TriangleAlert, Video } from 'lucide-react'
import { Link } from 'react-router-dom'
import { toast } from 'sonner'

import { resolveConnectionStatus, useAppContext } from '../../app/context'
import { ConflictTimeRange } from '../shared/ConflictWarning'
import { useCoarseNow, useNow } from '../shared/now-context'
import { useConflictPreview } from '../shared/useConflictPreview'
import { getFailureSummary, skipTimerTask, type RecordingFailureSummary } from '../../services/api'
import type { DiskStatus, RecordingTaskDto, TaskErrorLogEntry } from '../../types'
import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
import { AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from '@/components/ui/alert-dialog'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { Progress } from '@/components/ui/progress'
import { cn } from '@/lib/utils'
import { formatBytes, formatDateTime } from '../shared/format'
import { getRecordingBitrateKbps, isAutoRetry, normalizeStatus, pendingLabel } from '../shared/recording-task'
import { CancelTaskDialog, TaskRetryInfo } from '../shared/TaskRetry'
import { formatRecordingTime, formatRemaining, readThresholdGiB, thresholdBytes, thresholdKey } from '../shared/storage-forecast'
import { useRecordingRuntime } from '../shared/useRecordingRuntime'
import { useStorageForecast } from '../shared/useStorageForecast'
import { dayMs as nextDay } from '../tasks/task-filters'

const recentTsWindow = 15 * 60 * 1000
const clock = new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
const taskName = (task: RecordingTaskDto) => task.displayName || task.taskName || task.channelName

type OverviewAlert = {
  id: string
  kind: 'disk' | 'error' | 'warning'
  title: string
  message: string
  task?: RecordingTaskDto
  retry?: RecordingTaskDto
  timestamp?: number
}

const getAlerts = (tasks: RecordingTaskDto[], failures: RecordingFailureSummary | null | undefined,
  entries: TaskErrorLogEntry[], now: number, disk: DiskStatus | null, threshold: number, remaining: number | null) => {
  const alerts: OverviewAlert[] = []
  const active = new Map(tasks.map(task => [task.id, task]))
  for (const { task, failureCount, activeRetry } of failures?.items ?? []) {
    const retry = activeRetry ? active.get(activeRetry.id) ?? activeRetry : undefined
    alerts.push({
      id: `failed-${task.id}`, kind: retry ? 'warning' : 'error',
      title: `${task.channelName} · 录制失败${failureCount > 1 ? ` × ${failureCount}` : ''}`,
      message: task.errorMessage || taskName(task), task, retry, timestamp: Date.parse(task.finishedAt!),
    })
  }

  const latestTsEntries = new Map<number, TaskErrorLogEntry>()
  for (const entry of active.size === 0 ? [] : entries) {
    const task = active.get(entry.taskId)
    if (!task || normalizeStatus(task.status) !== 'Recording') continue
    const timestamp = Date.parse(entry.timestamp)
    if (!Number.isFinite(timestamp) || timestamp < now - recentTsWindow) continue
    const previous = latestTsEntries.get(entry.taskId)
    if (!previous || timestamp >= Date.parse(previous.timestamp)) latestTsEntries.set(entry.taskId, entry)
  }
  for (const entry of latestTsEntries.values()) {
    alerts.push({ id: `ts-${entry.taskId}`, kind: entry.severity, title: `${entry.channelName} · TS 异常`,
      message: entry.message, task: active.get(entry.taskId), timestamp: Date.parse(entry.timestamp) })
  }
  alerts.sort((left, right) => (right.timestamp ?? 0) - (left.timestamp ?? 0))

  if (disk && disk.freeBytes < threshold) {
    alerts.unshift({ id: 'disk', kind: 'disk', title: '录像磁盘空间不足', message: `剩余 ${formatBytes(disk.freeBytes)}，可前往录制管理检查占用。` })
  } else if (remaining !== null && remaining < threshold) {
    alerts.unshift({ id: 'disk', kind: 'disk', title: '预计磁盘空间不足',
      message: `按已知任务估算，24 小时后${formatRemaining(remaining)}，低于预警阈值。` })
  }
  return alerts
}

function DiskThreshold({ value, onChange }: { value: number | null; onChange: (value: number | null) => void }) {
  const [open, setOpen] = useState(false)
  const save = (next: number | null) => {
    try {
      if (next === null) window.localStorage.removeItem(thresholdKey)
      else window.localStorage.setItem(thresholdKey, String(next))
      onChange(next)
      setOpen(false)
    } catch {
      toast.error('浏览器存储不可用，无法保存阈值')
    }
  }
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger className="rounded px-1 py-1 underline decoration-dotted underline-offset-4 hover:text-white">
        预警阈值 · {value === null ? '自动' : `${value} GiB`}
      </PopoverTrigger>
      <PopoverContent align="end" className="w-72">
        <form className="space-y-3" onSubmit={event => {
          event.preventDefault()
          const next = Number(new FormData(event.currentTarget).get('threshold'))
          if (next > 0 && Number.isFinite(next * 1024 ** 3)) save(next)
          else toast.error('请输入有效的正数')
        }}>
          <label className="block text-sm font-medium" htmlFor="disk-threshold">剩余空间预警阈值（GiB）</label>
          <Input id="disk-threshold" name="threshold" type="number" min="0" step="any" required defaultValue={value ?? ''} placeholder="自定义阈值" />
          <p className="text-xs leading-5 text-muted-foreground">仅保存在此浏览器。自动取 20 GiB 与磁盘总容量 10% 中的较小值。</p>
          <div className="flex justify-end gap-2">
            <Button type="button" size="sm" variant="outline" onClick={() => save(null)}>恢复自动</Button>
            <Button type="submit" size="sm">保存</Button>
          </div>
        </form>
      </PopoverContent>
    </Popover>
  )
}

function CapacityBar({ label, count, limit }: { label: string; count: number; limit: number }) {
  if (limit <= 0) return null
  return (
    <Progress aria-label={`${label}占用比例`} value={Math.min(100, count / limit * 100)}
      className="h-1 bg-white/15" indicatorClassName={cn('motion-reduce:transition-none', count >= limit ? 'bg-amber-400' : 'bg-emerald-400')} />
  )
}

const Metric = ({ icon, label, value, unit, children, className }: {
  icon: ReactNode
  label: string
  value: string | number
  unit?: string
  children: ReactNode
  className?: string
}) => (
  <div className={cn('min-w-0', className)}>
    <dt className="flex items-center gap-2 text-xs font-medium text-[#b3c7c2] sm:text-sm">{icon}{label}</dt>
    <dd className="mt-1.5 flex flex-wrap items-baseline gap-x-1.5 sm:mt-2 gap-y-0.5 text-[#f2f8f5]">
      <span className="text-2xl font-semibold leading-none tracking-tight tabular-nums sm:text-3xl">{value}</span>
      {unit && <span className="text-xs text-[#b3c7c2] sm:text-sm">{unit}</span>}
    </dd>
    <dd className="mt-1.5 flex min-h-4 items-center text-xs leading-4 text-[#b3c7c2]">{children}</dd>
  </div>
)

const OverviewRow = ({ to, children, className }: {
  to: string
  children: ReactNode
  className?: string
}) => (
  <Link to={to} className={cn('group flex w-full items-center gap-3 rounded-md px-2 py-3 text-left transition-colors hover:bg-muted/50 focus-visible:outline focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-ring sm:px-3', className)}>
    {children}
    <ChevronRight aria-hidden="true" className="h-4 w-4 shrink-0 text-muted-foreground motion-safe:transition-transform motion-safe:group-hover:translate-x-0.5" />
  </Link>
)

const Empty = ({ children }: { children: ReactNode }) => (
  <p className="px-3 py-7 text-sm text-muted-foreground">{children}</p>
)

export default function OverviewPage() {
  const app = useAppContext()
  const nowDate = useNow()
  const connectionStatus = resolveConnectionStatus(app, nowDate.getTime())
  const [cancelTarget, setCancelTarget] = useState<RecordingTaskDto | null>(null)
  const [skipTarget, setSkipTarget] = useState<RecordingTaskDto | null>(null)
  const [skipping, setSkipping] = useState(false)
  const runtime = useRecordingRuntime(true)
  const { tasks, channels, taskErrorLog, totalBitrateKbps } = app
  const now = nowDate.getTime()
  const { disk, addedBytes, missing } = useStorageForecast(now)
  const [customGiB, setCustomGiB] = useState(readThresholdGiB)
  const threshold = thresholdBytes(disk?.totalBytes ?? 0, customGiB)
  const remaining = disk && addedBytes !== null ? disk.freeBytes - addedBytes : null
  const active = useMemo(() => tasks.filter(task => normalizeStatus(task.status) === 'Recording'), [tasks])
  const rate = runtime && active.length > 0 ? totalBitrateKbps : 0
  const partialRate = disk && rate > 0 && active.some(task => !(getRecordingBitrateKbps(task, now) > 0))
  const planned = useMemo(() => tasks.filter(task =>
    normalizeStatus(task.status) === 'Pending' && Date.parse(task.startTime) <= now + nextDay)
    .sort((left, right) => Date.parse(left.startTime) - Date.parse(right.startTime)), [tasks, now])
  const forecastTime = useCoarseNow(60_000)
  const [failures, setFailures] = useState<RecordingFailureSummary | null>()
  useEffect(() => {
    const controller = new AbortController()
    void getFailureSummary(controller.signal).then(summary => {
      if (!controller.signal.aborted) setFailures(summary)
    }).catch(() => {
      if (!controller.signal.aborted) setFailures(null)
    })
    return () => controller.abort()
  }, [app.taskRevision, forecastTime])
  const alerts = useMemo(() => getAlerts(tasks, failures, taskErrorLog, now, disk, threshold, remaining),
    [tasks, failures, taskErrorLog, now, disk, threshold, remaining])
  const { preview, error: forecastError } = useConflictPreview({
    from: forecastTime.toISOString(),
    until: new Date(forecastTime.getTime() + nextDay).toISOString(),
  })
  const conflict = preview?.conflicts[0]
  const alertCount = alerts.length + (failures ? failures.total - failures.items.length : 0) + (conflict ? 1 : 0)
  const statusKnown = runtime !== null && connectionStatus !== 'disconnected'
  const recording = statusKnown && runtime.activeWriterCount > 0
  const channelById = useMemo(() => new Map(channels.map(channel => [channel.id, channel])), [channels])
  const diskWarning = alerts[0]?.kind === 'disk'
  const [freeSpace, freeUnit] = disk ? formatBytes(disk.freeBytes).split(' ') : ['—']

  const confirmSkip = async () => {
    if (!skipTarget || skipping) return
    setSkipping(true)
    try {
      await skipTimerTask(skipTarget.id)
      setSkipTarget(null)
      toast.success('已跳过本次定时录制')
      void app.reloadTasks()
    } catch {
      void app.reloadTasks()
    } finally {
      setSkipping(false)
    }
  }

  return (
    <div className="mx-auto max-w-[1240px] space-y-5 pb-6 sm:space-y-6">
      {connectionStatus === 'disconnected' && (
        <p role="status" className="rounded-lg border border-amber-500/25 bg-amber-500/10 px-4 py-3 text-sm">服务连接中断，任务和磁盘状态可能已过时。</p>
      )}

      <section aria-labelledby="overview-active" className="motion-safe:animate-in motion-safe:fade-in motion-safe:slide-in-from-bottom-1">
        <div className="rounded-xl bg-[#162725] p-4 text-[#f2f8f5] sm:px-6 sm:py-5 dark:ring-1 dark:ring-white/10">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h2 id="overview-active" className="flex items-center gap-2 text-base font-semibold tracking-tight sm:text-xl">
              <span aria-hidden="true" className={cn('h-2 w-2 rounded-full', recording ? 'bg-emerald-400' : 'bg-[#82948f]')} />
              {!statusKnown ? '状态待确认' : recording ? `正在录制 ${runtime.activeWriterCount} 项` : '当前空闲'}
            </h2>
            <div className="flex flex-wrap items-center gap-1.5 sm:gap-2">
              {alertCount > 0 && (
                <a href="#overview-alerts" className="flex items-center gap-1.5 rounded-md bg-amber-300/10 px-2 py-1 text-xs font-medium text-amber-100 transition-colors hover:bg-amber-300/20">
                  <TriangleAlert aria-hidden="true" className="h-3.5 w-3.5" />{alertCount} 项需处理
                </a>
              )}
              <Link to="/tasks" className="flex items-center gap-1 rounded-md px-2 py-1 text-xs text-[#c5d8d1] transition-colors hover:bg-white/10 hover:text-white sm:text-sm">
                全部任务 <ChevronRight aria-hidden="true" className="h-4 w-4" />
              </Link>
            </div>
          </div>
          <dl className="mt-3 grid grid-cols-2 gap-x-3 gap-y-3 border-y border-white/15 py-3 sm:mt-4 sm:grid-cols-4 sm:gap-0 sm:py-4">
            <Metric icon={<Video aria-hidden="true" className="h-4 w-4" />} label="写盘任务" value={runtime?.activeWriterCount ?? '—'}
              unit={runtime ? `/ ${runtime.writerLimit} 个` : undefined} className="sm:pr-5">
              {runtime ? <CapacityBar label="写盘" count={runtime.activeWriterCount} limit={runtime.writerLimit} /> : '等待服务状态'}
            </Metric>
            <Metric icon={<Radio aria-hidden="true" className="h-4 w-4" />} label="收流占用" value={runtime?.activeSourceCount ?? '—'}
              unit={runtime ? `/ ${runtime.sourceLimit} 路` : undefined} className="border-l border-white/15 pl-3 sm:px-5">
              {runtime ? <CapacityBar label="收流" count={runtime.activeSourceCount} limit={runtime.sourceLimit} /> : '等待服务状态'}
            </Metric>
            <Metric icon={<Activity aria-hidden="true" className="h-4 w-4" />} label="总写入速率" value={runtime ? (totalBitrateKbps / 1000).toFixed(1) : '—'} unit={runtime ? 'Mbps' : undefined} className="sm:border-l sm:border-white/15 sm:px-5">
              {rate > 0 ? `可录 ${formatRecordingTime(disk?.freeBytes, rate)}${partialRate ? '（估算）' : ''}` : '各录像文件合计'}
            </Metric>
            <Metric icon={<HardDrive aria-hidden="true" className="h-4 w-4" />} label="磁盘剩余" value={freeSpace} unit={freeUnit} className="border-l border-white/15 pl-3 sm:pl-5">
              {disk ? (
                <span className="flex w-full items-center gap-2">
                  <Progress aria-label="磁盘空闲百分比" value={Math.min(100, disk.freeBytes / disk.totalBytes * 100)}
                    className="h-1 max-w-14 bg-white/15" indicatorClassName={cn('motion-reduce:transition-none', diskWarning ? 'bg-amber-400' : 'bg-emerald-400')} />
                  <span className="whitespace-nowrap">共 {formatBytes(disk.totalBytes)}</span>
                </span>
              ) : '空间数据不可用'}
            </Metric>
          </dl>
          <div className="mt-3 flex flex-wrap items-center justify-between gap-x-2 text-xs font-medium text-[#c5d8d1]">
            <span>未来 24 小时预测</span>
            <DiskThreshold value={customGiB} onChange={setCustomGiB} />
          </div>
          <div className="mt-1 flex flex-wrap gap-x-6 gap-y-1 text-xs leading-5 text-[#b3c7c2] tabular-nums sm:text-sm">
            <span>预计新增 <strong className="font-medium text-white">{addedBytes === null ? '未知' : formatBytes(addedBytes)}</strong>
              <span className={cn('ml-2', diskWarning && 'text-amber-200')}>{formatRemaining(remaining)}</span>
              {missing > 0 && <span className="ml-2 text-amber-200">{addedBytes !== null && '部分估算 · '}{missing} 项码率未知</span>}
            </span>
            <span>并发峰值 {preview ? (
              <strong className={cn('font-medium', conflict ? 'text-amber-200' : 'text-white')}>
                收流 {preview.peakSources}/{preview.sourceLimit} 路 · 写盘 {preview.peakWriters}/{preview.writerLimit} 个
                {preview.estimated && '（估算）'}
              </strong>
            ) : forecastError ? '暂时无法获取' : '计算中…'}</span>
          </div>
        </div>

        <ul aria-label="正在录制的任务" className="mt-2 divide-y border-b px-1 empty:hidden sm:px-3">
          {active.slice(0, 5).map(task => {
            const channel = channelById.get(task.channelId)
            const shared = runtime?.sharedTaskCounts[task.id] ?? 0
            const rate = getRecordingBitrateKbps(task, now)
            return (
              <li key={task.id}>
                <OverviewRow to={`/tasks?task=${task.id}`}>
                  <span aria-hidden="true" className="h-1.5 w-1.5 shrink-0 rounded-full bg-emerald-600 dark:bg-emerald-400" />
                  <div className="min-w-0 flex-1">
                    <p className="truncate text-sm font-semibold" title={taskName(task)}>{taskName(task)}</p>
                    <div className="mt-1 flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted-foreground">
                      <span>{task.channelName}</span>
                      {channel && <ChannelProtocolBadge url={channel.url} />}
                      <TaskRetryInfo task={task} />
                      {shared > 1 && <span className="text-emerald-700 dark:text-emerald-300">共享收流 · {shared} 个任务</span>}
                    </div>
                  </div>
                  <div className="shrink-0 text-right text-xs tabular-nums">
                    <p className="font-medium">{rate > 0 ? `${(rate / 1000).toFixed(1)} Mbps` : '等待数据'}</p>
                    {task.isLive && <p className="mt-1 text-muted-foreground">{clock.format(new Date(task.endTime))} 停录</p>}
                  </div>
                </OverviewRow>
              </li>
            )
          })}
        </ul>
      </section>

      <div className="grid gap-7 xl:grid-cols-[1.08fr_1fr] xl:gap-9 motion-safe:animate-in motion-safe:fade-in motion-safe:slide-in-from-bottom-1">
        <section aria-labelledby="overview-planned" className="min-w-0">
          <div className="flex items-baseline justify-between gap-2 border-b pb-3">
            <h2 id="overview-planned" className="text-lg font-semibold tracking-tight sm:text-xl">接下来要录</h2>
            <Link className="text-xs text-primary hover:underline" to="/tasks?status=Pending&range=next">未来 24 小时 · {planned.length} 项 ›</Link>
          </div>
          {planned.length === 0 ? <Empty>{runtime ? '暂无待录任务' : '正在获取录制计划…'}</Empty> : (
            <ul className="divide-y">
              {planned.slice(0, 5).map(task => {
                const start = new Date(task.startTime)
                const reason = runtime?.pendingReasons[task.id]
                const automatic = isAutoRetry(task)
                const waitingForCapacity = reason === 'sourceLimit' || reason === 'writerLimit'
                const onSameDay = start.toDateString() === new Date(now).toDateString()
                return (
                  <li key={task.id} className="sm:flex sm:items-center">
                    <OverviewRow to={`/tasks?task=${task.id}`} className="min-w-0 flex-1 gap-3 sm:gap-4">
                      <time dateTime={task.startTime} className="w-12 shrink-0 text-sm font-semibold tabular-nums sm:w-16">
                        {!onSameDay && <span className="block text-[11px] font-normal text-muted-foreground">{formatDateTime(start).slice(5, 10)}</span>}
                        {clock.format(start)}
                      </time>
                      <div className="min-w-0 flex-1 border-l pl-3">
                        <p className="truncate text-sm font-semibold" title={taskName(task)}>{taskName(task)}</p>
                        <p className="mt-1 truncate text-xs text-muted-foreground">
                          {task.channelName}{task.timerId != null && ' · 定时规则'}{task.autoRecRuleId != null && ' · EPG 自动录制'}
                        </p>
                        <TaskRetryInfo task={task} />
                      </div>
                      <span className={cn('max-w-[7rem] shrink-0 text-right text-xs leading-5 tabular-nums', waitingForCapacity ? 'text-amber-700 dark:text-amber-300' : 'text-muted-foreground')}>
                        {pendingLabel(task, reason, now) ?? '待录制'}
                      </span>
                    </OverviewRow>
                    {(automatic || task.timerId != null) && (
                      <div className="flex shrink-0 justify-end px-2 pb-2 sm:pb-0">
                        <Button type="button" variant="outline" size="sm" onClick={() => automatic ? setCancelTarget(task) : setSkipTarget(task)}>
                          {automatic ? '取消自动重试' : '跳过本次'}
                        </Button>
                      </div>
                    )}
                  </li>
                )
              })}
            </ul>
          )}
        </section>

        <section aria-labelledby="overview-alerts" className={cn('min-w-0', alertCount > 0 && 'order-first xl:order-none')}>
          <div className="flex items-baseline justify-between gap-2 border-b pb-3">
            <h2 id="overview-alerts" className="scroll-mt-20 text-lg font-semibold tracking-tight sm:text-xl">需要处理</h2>
            <Link className="text-xs text-primary hover:underline" to="/tasks?tab=completed&status=Failed&range=recent">查看近 24 小时失败 ›</Link>
          </div>
          {failures === null && <p role="status" className="py-2 text-sm text-muted-foreground">暂时无法获取录制失败摘要</p>}
          {alertCount === 0 ? failures !== null && <Empty>{runtime && failures ? '暂无需要处理的异常' : '正在获取异常状态…'}</Empty> : (
            <ul className="divide-y">
              {preview && conflict && (
                <li>
                  <OverviewRow to={`/tasks?view=timeline&date=${formatDateTime(new Date(conflict.startTime)).slice(0, 10)}`}>
                    <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-md bg-amber-500/10 text-amber-700 dark:text-amber-300">
                      <TriangleAlert aria-hidden="true" className="h-4 w-4" />
                    </span>
                    <div className="min-w-0 flex-1">
                      <p className="text-sm font-semibold">{conflict.sources > preview.sourceLimit && conflict.writers > preview.writerLimit
                        ? '收流和写盘可能超限' : conflict.sources > preview.sourceLimit ? '收流可能超限' : '写盘可能超限'}</p>
                      <p className="mt-1 text-xs leading-5 text-muted-foreground">首个冲突时段：<ConflictTimeRange interval={conflict} /></p>
                    </div>
                  </OverviewRow>
                </li>
              )}
              {alerts.slice(0, 5).map(alert => {
                const Icon = alert.kind === 'disk' ? HardDrive : alert.kind === 'error' ? CircleAlert : TriangleAlert
                const retry = alert.retry
                const pending = retry && normalizeStatus(retry.status) === 'Pending'
                return (
                  <li key={alert.id}>
                    <OverviewRow to={alert.task ? `/tasks?task=${alert.task.id}` : '/recordings'}>
                      <span className={cn('flex h-8 w-8 shrink-0 items-center justify-center rounded-md', alert.kind === 'error'
                        ? 'bg-red-500/10 text-red-700 dark:text-red-300' : 'bg-amber-500/10 text-amber-700 dark:text-amber-300')}>
                        <Icon aria-hidden="true" className="h-4 w-4" />
                      </span>
                      <div className="min-w-0 flex-1">
                        <p className="text-sm font-semibold">{alert.title}</p>
                        {alert.task && !retry && <TaskRetryInfo task={alert.task} />}
                        <p className="mt-1 line-clamp-2 text-xs leading-5 text-muted-foreground">{alert.message}</p>
                      </div>
                      {alert.timestamp !== undefined && <time dateTime={new Date(alert.timestamp).toISOString()} className="shrink-0 text-xs tabular-nums text-muted-foreground">{clock.format(alert.timestamp)}</time>}
                    </OverviewRow>
                    {retry && (
                      <div className="flex flex-wrap items-center justify-between gap-2 pb-3 pl-[52px] pr-2 text-xs sm:pl-14">
                        <Link className="text-primary hover:underline" to={`/tasks?task=${retry.id}`}>
                          {isAutoRetry(retry) ? `自动重试第 ${retry.autoRetryAttempt} 次` : '手动重试'} #{retry.id} · {' '}
                          {pending ? pendingLabel(retry, runtime?.pendingReasons[retry.id], now) ?? '等待中' : '录制中'}
                        </Link>
                        {pending && isAutoRetry(retry) && (
                          <Button size="sm" variant="outline" onClick={() => setCancelTarget(retry)}>取消自动重试</Button>
                        )}
                      </div>
                    )}
                  </li>
                )
              })}
            </ul>
          )}
        </section>
      </div>
      {cancelTarget && <CancelTaskDialog task={cancelTarget} onClose={() => setCancelTarget(null)} />}
      <AlertDialog open={skipTarget !== null} onOpenChange={open => { if (!open && !skipping) setSkipTarget(null) }}>
        <AlertDialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-md">
          <AlertDialogHeader>
            <AlertDialogTitle>仅跳过这一次录制？</AlertDialogTitle>
            <AlertDialogDescription>
              将跳过「{skipTarget && taskName(skipTarget)}」这一次录制，后续仍按定时规则执行。
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel disabled={skipping}>取消</AlertDialogCancel>
            <AlertDialogAction disabled={skipping} onClick={event => {
              event.preventDefault()
              void confirmSkip()
            }}>
              {skipping ? '正在跳过…' : '确认跳过'}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  )
}
