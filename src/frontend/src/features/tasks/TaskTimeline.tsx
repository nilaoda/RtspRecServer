import { useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { ChevronLeft, ChevronRight, TriangleAlert } from 'lucide-react'
import { ConflictTimeRange } from '../shared/ConflictWarning'
import { useConflictPreview } from '../shared/useConflictPreview'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { cn } from '@/lib/utils'
import type { RecordingTaskDto, RecordingTaskRuntimeSnapshot } from '../../types'
import { formatDateTime } from '../shared/format'
import { normalizeStatus, pendingLabel } from '../shared/recording-task'
import { TaskRetryInfo } from '../shared/TaskRetry'
import { timelineDay, timelineEntries } from './task-timeline'

const taskName = (task: RecordingTaskDto) => task.displayName || task.taskName || `#${task.id}`

function taskTime(task: RecordingTaskDto, date: string) {
  const time = (iso: string) => {
    const local = formatDateTime(new Date(iso))
    return local.startsWith(date) ? local.slice(11, 16) : local.slice(5, 16)
  }
  return `${time(task.startTime)} – ${time(task.endTime)}`
}

function TaskLabel({ task, date, conflict, waiting }: {
  task: RecordingTaskDto
  date?: string
  conflict: boolean
  waiting: string | null
}) {
  const recording = normalizeStatus(task.status) === 'Recording'
  return (
    <div className="min-w-0 px-3 py-2">
      <div className="flex items-center gap-2 text-sm">
        {conflict && <TriangleAlert role="img" aria-label="涉及并发冲突" className="size-4 shrink-0 text-amber-600 dark:text-amber-400" />}
        <span className="truncate font-medium">{task.channelName || `频道 ${task.channelId}`}</span>
        <span className={cn('shrink-0 text-xs', recording ? 'font-medium text-primary' : 'text-muted-foreground')}>
          {recording ? '录制中' : waiting ?? '待录'}
        </span>
      </div>
      <div className="truncate text-xs text-muted-foreground">{taskName(task)}</div>
      <TaskRetryInfo task={task} />
      {date && <div className="mt-1 text-xs tabular-nums">{taskTime(task, date)}</div>}
    </div>
  )
}

export default function TaskTimeline({ tasks, now, runtime, onDate }: {
  tasks: RecordingTaskDto[]
  runtime: RecordingTaskRuntimeSnapshot | null
  now: Date
  onDate: (date: string) => void
}) {
  const [params] = useSearchParams()
  const [expanded, setExpanded] = useState(false)
  const day = timelineDay(params.get('date'), now)
  const { entries, catchups } = timelineEntries(tasks, day, now.getTime())
  const byChannel = [...entries].sort((a, b) => a.task.channelId - b.task.channelId)
  const isToday = now.getTime() >= day.from && now.getTime() < day.until
  const { preview, error, loading } = useConflictPreview(day.until > now.getTime() ? {
    from: new Date(day.from).toISOString(), until: new Date(day.until).toISOString(),
  } : null)
  const conflicts = preview?.conflicts ?? []
  const conflictIds = new Set(conflicts.flatMap(interval => interval.taskIds))
  const taskLabel = (task: RecordingTaskDto, date?: string) => (
    <TaskLabel task={task} date={date} conflict={conflictIds.has(task.id)}
      waiting={task.retryOfTaskId != null ? pendingLabel(task, runtime?.pendingReasons[task.id], now.getTime()) : null} />
  )
  const detailLink = (id: number) => {
    const next = new URLSearchParams(params)
    next.set('task', String(id))
    return `/tasks?${next}`
  }
  return (
    <section aria-label="录制时间轴">
      <div className="flex flex-wrap items-center gap-1.5 border-b border-border px-3 py-3 sm:gap-2 sm:px-4">
        <Button variant="outline" size="icon" className="size-9" aria-label="前一天" onClick={() => onDate(day.previous)}><ChevronLeft className="h-4 w-4" /></Button>
        <Input type="date" aria-label="时间轴日期" className="h-9 w-36" value={day.date} onChange={event => onDate(event.target.value)} />
        <Button variant="outline" size="icon" className="size-9" aria-label="后一天" onClick={() => onDate(day.next)}><ChevronRight className="h-4 w-4" /></Button>
        <Button size="sm" className="h-9" variant={isToday ? 'secondary' : 'outline'} onClick={() => onDate('')}>今天</Button>
        <span className="w-full pt-1 text-xs text-muted-foreground sm:ml-auto sm:w-auto sm:pt-0">
          已生成的活动任务 · {entries.length + catchups.length} 项
        </span>
      </div>
      {(loading || error) && <p className="border-b px-4 py-2 text-xs text-muted-foreground">
        {loading ? '正在检查并发需求…' : '并发预判暂时不可用'}
      </p>}
      {preview && (
        <div className="border-b border-border bg-surface px-3 py-2 text-xs leading-5 sm:px-4">
          <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
            <span className="text-muted-foreground">{isToday ? '今日余下时段' : '当天'} · 全部任务峰值{preview.estimated && '（估算）'}</span>
            <span className="tabular-nums">收流 {preview.peakSources}/{preview.sourceLimit} 路 · 写盘 {preview.peakWriters}/{preview.writerLimit} 个</span>
            {conflicts.length > 0 ? (
              <button type="button" className="flex items-center gap-1 font-medium text-warning underline underline-offset-4"
                aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>
                <TriangleAlert className="size-3.5" />{expanded ? '收起冲突时段' : '查看冲突时段'}
              </button>
            ) : <span className="text-muted-foreground">未发现并发冲突</span>}
          </div>
          {expanded && conflicts.length > 0 && (
            <div className="mt-2 rounded-md border border-warning/30 bg-warning/10 p-2">
              <p>以下时段可能需要排队。预判包含筛选隐藏的任务，未模拟排队后实际开录时间。</p>
              <ul className="max-h-48 divide-y overflow-auto tabular-nums">
                {conflicts.map(interval => (
                  <li key={interval.startTime} className="flex flex-wrap gap-x-3 py-1">
                    <span><ConflictTimeRange interval={interval} /></span>
                    {interval.sources > preview.sourceLimit && <strong>收流 {interval.sources}/{preview.sourceLimit}</strong>}
                    {interval.writers > preview.writerLimit && <strong>写盘 {interval.writers}/{preview.writerLimit}</strong>}
                    {interval.taskIds.slice(0, 12).map(id => <Link key={id} className="underline" to={detailLink(id)}>#{id}</Link>)}
                    {interval.taskIds.length > 12 && <span>等 {interval.writers} 项</span>}
                  </li>
                ))}
              </ul>
              {preview.truncated && <p>仅显示部分冲突和任务，峰值已按全部任务计算。</p>}
            </div>
          )}
        </div>
      )}
      {catchups.length > 0 && (
        <div className="border-b bg-muted/20 p-3">
          <h3 className="mb-2 text-xs font-medium text-muted-foreground">回看下载与排队 · 以下为原节目时间</h3>
          <div className="grid gap-2 sm:grid-cols-2 xl:grid-cols-3">
            {catchups.map(task => (
              <Link key={task.id} to={detailLink(task.id)} className="min-w-0 rounded-md border bg-card hover:bg-muted">
                {taskLabel(task, day.date)}
              </Link>
            ))}
          </div>
        </div>
      )}
      {!entries.length && !catchups.length && <p className="p-8 text-center text-sm text-muted-foreground">当天没有符合条件的活动任务</p>}
      {entries.length > 0 && (
        <div className="hidden lg:block">
          <div className="sticky top-0 z-20 flex items-center border-b border-border bg-surface py-2 text-xs text-muted-foreground">
            <span className="w-56 px-3">频道 / 计划时间</span>
            <div className="relative mr-5 h-4 flex-1 tabular-nums">
              {day.ticks.map(tick => <span key={tick.hour} className="absolute -translate-x-1/2" style={{ left: tick.left }}>{tick.hour}:00</span>)}
            </div>
          </div>
          <div className="relative divide-y divide-border/70">
            <div aria-hidden="true" className="pointer-events-none absolute inset-y-0 right-5 left-56 border-0">
              {day.ticks.map(tick => <div key={tick.hour} className="absolute inset-y-0 border-l border-border/60" style={{ left: tick.left }} />)}
              {conflicts.map(interval => (
                <div key={interval.startTime} className="absolute inset-y-0 min-w-px bg-warning/15"
                  style={{ left: day.percent(Date.parse(interval.startTime)), right: `calc(100% - ${day.percent(Date.parse(interval.endTime))})` }} />
              ))}
              {isToday && <div className="absolute inset-y-0 z-10 border-l-2 border-destructive" style={{ left: day.percent(now.getTime()) }} />}
            </div>
            {byChannel.map(({ task, start, end }) => (
              <Link key={task.id} to={detailLink(task.id)} title={`#${task.id} · ${taskName(task)}`}
                className="grid grid-cols-[14rem_minmax(0,1fr)] items-center transition-colors hover:bg-muted/40 focus-visible:bg-muted/50 focus-visible:outline-none">
                {taskLabel(task)}
                <div className="relative mr-5 h-9">
                  <div className={cn('absolute h-4 min-w-1 rounded-sm', normalizeStatus(task.status) === 'Recording'
                    ? 'bg-success' : 'bg-primary/25 ring-1 ring-inset ring-primary/45')}
                    style={{ left: day.percent(start), right: `calc(100% - ${day.percent(end)})` }} />
                  <span className="absolute bottom-0 z-10 -translate-x-1/2 whitespace-nowrap rounded bg-card/90 px-1 text-xs tabular-nums"
                    style={{ left: `clamp(5.5rem, ${day.percent((start + end) / 2)}, 100% - 5.5rem)` }}>
                    {taskTime(task, day.date)}
                  </span>
                </div>
              </Link>
            ))}
          </div>
        </div>
      )}
      <div className="lg:hidden">
        {entries.map(({ task, start }, index) => {
          const hour = new Date(start).getHours()
          const first = index === 0 || new Date(entries[index - 1].start).getHours() !== hour
          return (
            <div key={task.id}>
              {first && <h3 className="bg-surface px-3 py-1.5 text-xs font-medium text-muted-foreground">{hour}:00</h3>}
              <Link className="flex items-center justify-between border-b border-border/70 pr-3 transition-colors hover:bg-muted/40" to={detailLink(task.id)}>
                {taskLabel(task, day.date)}
                <ChevronRight className="size-4 shrink-0 text-muted-foreground" />
              </Link>
            </div>
          )
        })}
      </div>
    </section>
  )
}
