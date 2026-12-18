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

const normalizeName = (name: string) => name.normalize('NFKC').replace(/\s+/g, '').toLowerCase()

// 比较键：去空白 → 去分隔符（- _ · 等）→ 去画质/编码/帧率后缀（超高清/4K/HD/AVS2/50P 等），
// 使同一频道的不同画质、编码写法归并为相同的比较键。
// 不剥离 "+" 与数字，避免不同频道号或带加号的频道混淆。
const stripSeparators = (name: string) => name.replace(/[-_·・.。,，()（）【】[\]]+/g, '')
const frameRateSuffixPattern = /(?:24|25|30|50|60|120)(?:p|fps)$/i
const qualitySuffixPattern = /(?:超高清|高清|标清|超清|蓝光|hdr|fhd|uhd|hd)$/i
const codecSuffixPattern = /(?:avs2|avs\+|avs|hevc|h265|h264|x265|x264|vp9|av1)$/i
const resolutionSuffixPattern = /(?:4k|8k)$/i

const stripQualitySuffix = (name: string) => {
  let current = name
  while (true) {
    const withoutFrameRate = current.replace(frameRateSuffixPattern, '')
    if (withoutFrameRate !== current) {
      current = withoutFrameRate
      continue
    }

    const withoutQuality = current.replace(qualitySuffixPattern, '').replace(/[-_·・]+$/, '')
    if (withoutQuality !== current) {
      current = withoutQuality
      continue
    }

    const withoutCodec = current.replace(codecSuffixPattern, '').replace(/[-_·・]+$/, '')
    if (withoutCodec !== current && withoutCodec) {
      current = withoutCodec
      continue
    }

    const withoutResolution = current.replace(resolutionSuffixPattern, '')
    // 纯字母品牌名后的 4K/8K 视为频道名本身，其余情况作为画质后缀剥离。
    if (withoutResolution !== current && withoutResolution && !/^[a-z]+$/i.test(withoutResolution)) {
      current = withoutResolution.replace(/[-_·・]+$/, '')
      continue
    }

    return current
  }
}

// 常见台名缩写、加号写法别名归一化。
const normalizeAlias = (key: string) => {
  const plus = key.match(/^(.+\d)plus$/)
  if (plus) {
    return `${plus[1]}+`
  }

  const cetv = key.match(/^cetv(\d+)$/)
  if (cetv) {
    return `中国教育${cetv[1]}`
  }

  const education = key.match(/^(?:中国教育电视台|中国教育)(\d+)(?:频道)?$/)
  if (education) {
    return `中国教育${education[1]}`
  }

  if (key.startsWith('kaku')) {
    return `卡酷${key.slice(4)}`
  }

  return key
}

export const channelNameKey = (name: string) => normalizeAlias(stripQualitySuffix(stripSeparators(normalizeName(name))))

// 互相包含时的频道边界守卫：避免数字或加号等延续字符导致不同频道号/变体互相匹配；
// 前缀品牌词（如位于中文频道名前的英文缩写）不影响包含匹配。
const isDigit = (char: string) => /\d/.test(char)
const isAsciiAlphanumeric = (char: string) => /[a-z0-9]/i.test(char)
const containsWithDigitGuard = (longer: string, shorter: string): boolean => {
  if (!shorter) return false
  let start = longer.indexOf(shorter)
  while (start >= 0) {
    const end = start + shorter.length
    const before = start > 0 ? longer[start - 1] : ''
    const after = end < longer.length ? longer[end] : ''
    const shorterEndsWithDigit = /\d$/.test(shorter)
    const beforeConflict = isDigit(before)
    const afterConflict = isDigit(after)
      || (after === '+' && !shorter.endsWith('+'))
      || (shorterEndsWithDigit && isAsciiAlphanumeric(after))
      || (shorter.endsWith('+') && isAsciiAlphanumeric(after))
    if (!beforeConflict && !afterConflict) {
      return true
    }
    start = longer.indexOf(shorter, start + 1)
  }
  return false
}

export const namesRelated = (a: string, b: string) => {
  const ka = channelNameKey(a)
  const kb = channelNameKey(b)
  if (!ka || !kb) return false
  return containsWithDigitGuard(ka, kb) || containsWithDigitGuard(kb, ka)
}

export const matchRecordingChannel = (
  epgChannelName: string,
  channels: ChannelConfig[],
): ChannelConfig | null => {
  const target = channelNameKey(epgChannelName)
  if (!target) {
    return null
  }

  const exact = channels.find((channel) => channelNameKey(channel.name) === target)
  if (exact) {
    return exact
  }

  let best: ChannelConfig | null = null
  let bestLength = 0
  for (const channel of channels) {
    const name = channelNameKey(channel.name)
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