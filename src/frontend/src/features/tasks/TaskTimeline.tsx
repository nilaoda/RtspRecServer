import { Link, useSearchParams } from 'react-router-dom'
import { ChevronLeft, ChevronRight } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { cn } from '@/lib/utils'
import type { RecordingTaskDto } from '../../types'
import { formatDateTime } from '../shared/format'
import { normalizeStatus } from '../shared/recording-task'
import { timelineDay, timelineEntries } from './task-timeline'

const taskName = (task: RecordingTaskDto) => task.displayName || task.taskName || `#${task.id}`

function taskTime(task: RecordingTaskDto, date: string) {
  const time = (iso: string) => {
    const local = formatDateTime(new Date(iso))
    return local.startsWith(date) ? local.slice(11, 16) : local.slice(5, 16)
  }
  return `${time(task.startTime)} – ${time(task.endTime)}`
}

function TaskLabel({ task, date }: { task: RecordingTaskDto; date?: string }) {
  const recording = normalizeStatus(task.status) === 'Recording'
  return (
    <div className="min-w-0 px-3 py-2">
      <div className="flex items-center gap-2 text-sm">
        <span className="truncate font-medium">{task.channelName || `频道 ${task.channelId}`}</span>
        <span className={cn('shrink-0 text-xs', recording ? 'text-emerald-600 dark:text-emerald-400' : 'text-muted-foreground')}>
          {recording ? '录制中' : '待录'}
        </span>
      </div>
      <div className="truncate text-xs text-muted-foreground">{taskName(task)}</div>
      {date && <div className="mt-1 text-xs tabular-nums">{taskTime(task, date)}</div>}
    </div>
  )
}

export default function TaskTimeline({ tasks, now, onDate }: {
  tasks: RecordingTaskDto[]
  now: Date
  onDate: (date: string) => void
}) {
  const [params] = useSearchParams()
  const day = timelineDay(params.get('date'), now)
  const { entries, catchups } = timelineEntries(tasks, day, now.getTime())
  const byChannel = [...entries].sort((a, b) => a.task.channelId - b.task.channelId)
  const isToday = now.getTime() >= day.from && now.getTime() < day.until
  const detailLink = (id: number) => {
    const next = new URLSearchParams(params)
    next.set('task', String(id))
    return `/tasks?${next}`
  }
  return (
    <section aria-label="录制时间轴">
      <div className="flex flex-wrap items-center gap-1 border-b px-2 py-3 sm:gap-2 sm:px-4">
        <Button variant="outline" size="icon" className="size-8" aria-label="前一天" onClick={() => onDate(day.previous)}><ChevronLeft /></Button>
        <Input type="date" aria-label="时间轴日期" className="h-8 w-36" value={day.date} onChange={event => onDate(event.target.value)} />
        <Button variant="outline" size="icon" className="size-8" aria-label="后一天" onClick={() => onDate(day.next)}><ChevronRight /></Button>
        <Button size="sm" variant={isToday ? 'secondary' : 'outline'} onClick={() => onDate('')}>今天</Button>
        <span className="w-full pt-1 text-xs text-muted-foreground sm:ml-auto sm:w-auto sm:pt-0">
          已生成的活动任务 · {entries.length + catchups.length} 项
        </span>
      </div>
      {catchups.length > 0 && (
        <div className="border-b bg-muted/20 p-3">
          <h3 className="mb-2 text-xs font-medium text-muted-foreground">回看下载与排队 · 以下为原节目时间</h3>
          <div className="grid gap-2 sm:grid-cols-2 xl:grid-cols-3">
            {catchups.map(task => (
              <Link key={task.id} to={detailLink(task.id)} className="min-w-0 rounded-md border bg-card hover:bg-muted">
                <TaskLabel task={task} date={day.date} />
              </Link>
            ))}
          </div>
        </div>
      )}
      {!entries.length && !catchups.length && <p className="p-8 text-center text-sm text-muted-foreground">当天没有符合条件的活动任务</p>}
      {entries.length > 0 && (
        <div className="hidden lg:block">
          <div className="sticky top-0 z-20 flex items-center border-b bg-card py-2 text-xs text-muted-foreground">
            <span className="w-56 px-3">频道 / 计划时间</span>
            <div className="relative mr-5 h-4 flex-1 tabular-nums">
              {day.ticks.map(tick => <span key={tick.hour} className="absolute -translate-x-1/2" style={{ left: tick.left }}>{tick.hour}:00</span>)}
            </div>
          </div>
          <div className="relative divide-y">
            <div aria-hidden="true" className="pointer-events-none absolute inset-y-0 right-5 left-56 border-0">
              {day.ticks.map(tick => <div key={tick.hour} className="absolute inset-y-0 border-l" style={{ left: tick.left }} />)}
              {isToday && <div className="absolute inset-y-0 z-10 border-l-2 border-rose-500" style={{ left: day.percent(now.getTime()) }} />}
            </div>
            {byChannel.map(({ task, start, end }) => (
              <Link key={task.id} to={detailLink(task.id)} title={`#${task.id} · ${taskName(task)}`}
                className="grid grid-cols-[14rem_minmax(0,1fr)] items-center hover:bg-muted/40 focus-visible:bg-muted">
                <TaskLabel task={task} />
                <div className="relative mr-5 h-9">
                  <div className={cn('absolute h-4 min-w-1 rounded-sm', normalizeStatus(task.status) === 'Recording'
                    ? 'bg-emerald-600' : 'bg-sky-500/60 ring-1 ring-inset ring-sky-600/50')}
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
              {first && <h3 className="bg-muted/40 px-3 py-1 text-xs font-medium text-muted-foreground">{hour}:00</h3>}
              <Link className="flex items-center justify-between border-b pr-3 hover:bg-muted" to={detailLink(task.id)}>
                <TaskLabel task={task} date={day.date} />
                <ChevronRight className="size-4 shrink-0 text-muted-foreground" />
              </Link>
            </div>
          )
        })}
      </div>
    </section>
  )
}
