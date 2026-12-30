import { formatBytes } from '../shared/format.ts'

const pad = (value: number) => String(value).padStart(2, '0')

export type TaskTimeDisplay = {
  first: string
  second: string
  crossDay: boolean
}

export function formatBitrateKbps(kbps: number) {
  if (!Number.isFinite(kbps) || kbps <= 0) return '--'
  return kbps >= 1000 ? `${(kbps / 1000).toFixed(1)} Mbps` : `${kbps.toFixed(1)} kbps`
}

export function formatTaskBytes(bytes: number) {
  if (!Number.isFinite(bytes) || bytes <= 0) return '--'
  if (bytes >= 1024 ** 3) return formatBytes(bytes)
  if (bytes >= 1024 ** 2) return `${Math.round(bytes / 1024 ** 2)} MB`
  return formatBytes(bytes)
}

export function formatPlannedDuration(milliseconds: number) {
  if (!Number.isFinite(milliseconds) || milliseconds <= 0) return '--'
  if (milliseconds < 60_000) return `${Math.max(1, Math.round(milliseconds / 1000))} 秒`
  const totalMinutes = Math.round(milliseconds / 60_000)
  const hours = Math.floor(totalMinutes / 60)
  const minutes = totalMinutes % 60
  if (hours === 0) return `${minutes} 分钟`
  if (minutes === 0) return `${hours} 小时`
  return `${hours} 小时 ${minutes} 分钟`
}

const calendarDayDiff = (date: Date, now: Date) => {
  const utcDay = (value: Date) => Date.UTC(value.getFullYear(), value.getMonth(), value.getDate())
  return Math.round((utcDay(date) - utcDay(now)) / 86_400_000)
}

export function taskTimeDisplay(startMs: number, endMs: number, nowMs: number): TaskTimeDisplay {
  if (!Number.isFinite(startMs) || !Number.isFinite(endMs) || !Number.isFinite(nowMs)) {
    return { first: '--', second: '', crossDay: false }
  }
  const start = new Date(startMs)
  const end = new Date(endMs)
  const now = new Date(nowMs)
  const clock = (value: Date) => `${pad(value.getHours())}:${pad(value.getMinutes())}`
  const monthDay = (value: Date) => `${pad(value.getMonth() + 1)}-${pad(value.getDate())}`
  const sameDay =
    start.getFullYear() === end.getFullYear() &&
    start.getMonth() === end.getMonth() &&
    start.getDate() === end.getDate()

  if (!sameDay) {
    return {
      first: `${clock(start)} – ${clock(end)}`,
      second: `${monthDay(start)} → ${monthDay(end)} 跨日`,
      crossDay: true,
    }
  }

  const dayDiff = calendarDayDiff(start, now)
  let second: string
  if (dayDiff === 0) second = '今天'
  else if (dayDiff === -1) second = '昨天'
  else if (dayDiff === 1) second = '明天'
  else if (start.getFullYear() === now.getFullYear()) second = monthDay(start)
  else second = `${start.getFullYear()}-${monthDay(start)}`

  return {
    first: `${clock(start)} – ${clock(end)}`,
    second,
    crossDay: false,
  }
}
