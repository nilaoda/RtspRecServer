import type { ChannelConfig, RecordingSourceBitrate, RecordingTaskDto } from '../../types'
import { dayMs } from '../tasks/task-filters.ts'
import { formatBytes } from './format.ts'
import { getRecordingSourceMode, isHlsSource } from './recording-source.ts'
import { getRecordingBitrateKbps, normalizeStatus } from './recording-task.ts'

const gib = 1024 ** 3
export const thresholdKey = 'rtsp_disk_threshold_gib'

export function readThresholdGiB() {
  try {
    const value = Number(window.localStorage.getItem(thresholdKey))
    return Number.isFinite(value * gib) && value > 0 ? value : null
  } catch {
    return null
  }
}

export const thresholdBytes = (total: number, customGiB: number | null) =>
  customGiB === null ? Math.min(20 * gib, total / 10) : customGiB * gib

export function formatRecordingTime(freeBytes: number | undefined, kbps: number) {
  if (freeBytes == null || !Number.isFinite(kbps) || kbps <= 0) return '未知'
  const minutes = Math.floor(freeBytes / (kbps * 125) / 60)
  if (minutes === 0) return freeBytes === 0 ? '0 分钟' : '不足 1 分钟'
  if (minutes < 60) return `${minutes} 分钟`
  const hours = Math.floor(minutes / 60)
  if (hours < 24) return `${hours} 小时 ${minutes % 60} 分钟`
  return `${Math.floor(hours / 24)} 天 ${hours % 24} 小时`
}

export const formatRemaining = (bytes: number | null) => bytes == null
  ? '余量未知'
  : bytes < 0 ? `缺口 ${formatBytes(-bytes)}` : `剩余 ${formatBytes(bytes)}`

// 与服务端一致：频道 ID 可能复用，只能使用同 ID、同源的统计。
export const indexBitrates = (items: RecordingSourceBitrate[]) => new Map(items.map(item =>
  [`${item.channelId}:${item.channelSourceKey}`, item.bitrateKbps]))

type Rates = ReadonlyMap<string, number>

export function estimateDraftBytes(channel: ChannelConfig, start: number, end: number, now: number,
  lookback: boolean, rates: Rates) {
  const rate = rates.get(`${channel.id}:${channel.sourceKey}`)
  if (!rate || !channel.sourceKey) return null
  // 过去的 RTSP 时段和超过一分钟前开始的 HLS 窗口按回看录制。
  const live = !lookback && getRecordingSourceMode(channel.url) === 'live' &&
    !(isHlsSource(channel.url) && start < now - 60_000)
  const duration = end - (live ? Math.max(start, now) : start)
  return duration > 0 ? Math.round(duration * rate / 8) : null
}

export function forecastStorage(tasks: RecordingTaskDto[], rates: Rates, now: number) {
  let addedBytes = 0
  let estimated = 0
  let missing = 0
  for (const task of tasks) {
    const status = normalizeStatus(task.status)
    if (task.isSkipped || (status !== 'Pending' && status !== 'Recording')) continue
    const start = Date.parse(task.startTime)
    const end = Math.min(Date.parse(task.endTime), now + dayMs)
    const live = task.isLive && !task.isLookback
    const duration = end - (live ? Math.max(start, now) : start)
    const recording = status === 'Recording'
    const pcrMs = recording ? Math.max(0, task.pcrElapsedSeconds ?? 0) * 1000 : 0
    const remainingMs = live ? duration : duration - pcrMs
    if (remainingMs <= 0) continue
    let rate = task.channelSourceKey ? rates.get(`${task.channelId}:${task.channelSourceKey}`) : undefined
    if (recording && pcrMs > 0 && task.bytesWritten > 0) {
      rate = task.bytesWritten * 8 / pcrMs
    } else if (!rate && recording && live) {
      rate = getRecordingBitrateKbps(task, now)
    }
    if (!rate || rate <= 0 || !Number.isFinite(rate) || !Number.isFinite(remainingMs)) {
      missing++
      continue
    }

    // 回看优先按 PCR 扣除进度，缺少 PCR 才减去已写字节。kbps × ms / 8 = 字节。
    const written = recording && !live && !pcrMs ? task.bytesWritten : 0
    addedBytes += Math.max(0, remainingMs * rate / 8 - written)
    estimated++
  }
  return { addedBytes: missing > 0 && estimated === 0 ? null : Math.round(addedBytes), missing }
}
