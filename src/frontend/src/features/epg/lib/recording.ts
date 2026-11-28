import type { ChannelConfig, RecordingStatus, RecordingTaskDto } from '../../../types'
import type { EpgProgram } from '../types/epg'

const statusKeys = ['Pending', 'Recording', 'Completed', 'Failed', 'Stopped'] as const
export type RecordingStatusKey = (typeof statusKeys)[number]

export const normalizeStatus = (value: RecordingStatus): RecordingStatusKey => {
  if (typeof value === 'number') {
    return statusKeys[value] ?? 'Pending'
  }
  return (statusKeys as readonly string[]).includes(value) ? (value as RecordingStatusKey) : 'Pending'
}

export const isActiveTask = (task: RecordingTaskDto) => {
  const status = normalizeStatus(task.status)
  return status === 'Pending' || status === 'Recording'
}

const normalizeName = (name: string) => name.replace(/\s+/g, '').toLowerCase()

// 比较键：去空白 → 去分隔符（- _ · 等）→ 去画质后缀（高清/HD 等），
// 使 "CCTV-1"、"CCTV1高清"、"CCTV16-HD" 与 "CCTV1"、"CCTV16" 视为同一频道。
// 不剥离 "+"（CCTV5+ 与 CCTV5 是不同频道）与数字（CCTV1 ≠ CCTV12）。
const stripSeparators = (name: string) => name.replace(/[-_·・.。,，()（）【】\[\]]+/g, '')
const stripQualitySuffix = (name: string) =>
  name
    .replace(/(高清|标清|超清|蓝光|fhd|uhd|hd)+$/i, '')
    .replace(/[-_·・]+$/, '')

const compareKey = (name: string) => stripQualitySuffix(stripSeparators(normalizeName(name)))

// 互相包含时的数字边界守卫：CCTV1 不能匹配 CCTV12（边界处是数字）
const containsWithDigitGuard = (longer: string, shorter: string): boolean => {
  if (!shorter) return false
  let start = longer.indexOf(shorter)
  while (start >= 0) {
    const end = start + shorter.length
    const before = start > 0 ? longer[start - 1] : ''
    const after = end < longer.length ? longer[end] : ''
    if ((!before || !/\d/.test(before)) && (!after || !/\d/.test(after))) {
      return true
    }
    start = longer.indexOf(shorter, start + 1)
  }
  return false
}

export const namesRelated = (a: string, b: string) => {
  const ka = compareKey(a)
  const kb = compareKey(b)
  if (!ka || !kb) return false
  return containsWithDigitGuard(ka, kb) || containsWithDigitGuard(kb, ka)
}

export const matchRecordingChannel = (
  epgChannelName: string,
  channels: ChannelConfig[],
): ChannelConfig | null => {
  const target = compareKey(epgChannelName)
  if (!target) {
    return null
  }

  const exact = channels.find((channel) => compareKey(channel.name) === target)
  if (exact) {
    return exact
  }

  let best: ChannelConfig | null = null
  let bestLength = 0
  for (const channel of channels) {
    const name = compareKey(channel.name)
    if (!name || !(containsWithDigitGuard(name, target) || containsWithDigitGuard(target, name))) {
      continue
    }
    const length = Math.min(name.length, target.length)
    if (length > bestLength) {
      best = channel
      bestLength = length
    }
  }
  return best
}

export const findReservedTaskWithChannel = (
  program: EpgProgram,
  matched: ChannelConfig | null,
  epgChannelName: string,
  tasks: RecordingTaskDto[],
): RecordingTaskDto | null => {
  const start = program.startTime.getTime()
  const end = program.endTime.getTime()

  for (const task of tasks) {
    if (!isActiveTask(task)) {
      continue
    }
    const channelMatches =
      (matched != null && task.channelId === matched.id) || namesRelated(task.channelName, epgChannelName)
    if (!channelMatches) {
      continue
    }
    const taskStart = new Date(task.startTime).getTime()
    const taskEnd = new Date(task.endTime).getTime()
    const overlap = Math.min(taskEnd, end) - Math.max(taskStart, start)
    // 提前/延后填充可能跨入相邻节目，仅当重叠覆盖节目大半时长时才视为已预约，避免误标下一个节目。
    if (overlap > 0 && overlap >= (end - start) * 0.5) {
      return task
    }
  }
  return null
}

export const findReservedTask = (
  program: EpgProgram,
  epgChannelName: string,
  channels: ChannelConfig[],
  tasks: RecordingTaskDto[],
): RecordingTaskDto | null => {
  const matched = matchRecordingChannel(epgChannelName, channels)
  return findReservedTaskWithChannel(program, matched, epgChannelName, tasks)
}