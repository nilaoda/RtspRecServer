import type { RecordingTaskDto } from '../../types'
import { formatDateTime } from '../shared/format.ts'
import { normalizeStatus } from '../shared/recording-task.ts'

export const localDate = (date: Date) => formatDateTime(date).slice(0, 10)

export function timelineDay(value: string | null, now: Date) {
  const date = new Date(`${value}T00:00:00`)
  const day = value && /^\d{4}-\d{2}-\d{2}$/.test(value) && localDate(date) === value ? date : now
  // 前后日按本地日历构造，夏令时切换当天可能不是 24 小时。
  const at = (offset: number, hour = 0) => new Date(day.getFullYear(), day.getMonth(), day.getDate() + offset, hour)
  const from = at(0).getTime()
  const until = at(1).getTime()
  const percent = (time: number) => `${(time - from) / (until - from) * 100}%`
  return {
    date: localDate(day), previous: localDate(at(-1)), next: localDate(at(1)), from, until, percent,
    ticks: [0, 3, 6, 9, 12, 15, 18, 21, 24].map(hour => ({ hour, left: percent(at(0, hour).getTime()) })),
  }
}

export function timelineEntries(tasks: RecordingTaskDto[], day: ReturnType<typeof timelineDay>, now: number) {
  const entries: { task: RecordingTaskDto; start: number; end: number }[] = []
  const catchups: RecordingTaskDto[] = []
  for (const task of tasks) {
    const status = normalizeStatus(task.status)
    if (task.isSkipped || (status !== 'Recording' && status !== 'Pending')) continue
    const start = Date.parse(task.startTime)
    const end = Date.parse(task.endTime)
    if (!(start < end)) continue
    // 历史节目的下载仍在占用今天的资源，不能画在原节目播出时段。
    if ((!task.isLive || task.isLookback) && end <= now) {
      if (day.from <= now && now < day.until) catchups.push(task)
    } else if (start < day.until && end > day.from) {
      entries.push({ task, start: Math.max(day.from, start), end: Math.min(day.until, end) })
    }
  }
  entries.sort((a, b) => a.start - b.start || a.task.id - b.task.id)
  return { entries, catchups }
}
