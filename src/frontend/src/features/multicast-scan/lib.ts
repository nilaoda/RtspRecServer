import type {
  ChannelConfig,
  ChannelProbeResult,
  MulticastScanRequest,
  MulticastScanResult,
  MulticastScanSnapshot,
} from '../../types'

export type MulticastScanFormState = {
  localAddress: string
  addressMode: 'template' | 'range'
  addressTemplate: string
  startAddress: string
  endAddress: string
  ports: string
  durationSeconds: number
  concurrency: number
  skipExisting: boolean
}

export const defaultMulticastScanForm: MulticastScanFormState = {
  localAddress: '',
  addressMode: 'template',
  addressTemplate: '239.1.{1-254}.1',
  startAddress: '239.1.1.1',
  endAddress: '239.1.1.254',
  ports: '5000',
  durationSeconds: 3,
  concurrency: 8,
  skipExisting: true,
}

export const buildMulticastScanRequest = (form: MulticastScanFormState): MulticastScanRequest => ({
  localAddress: form.localAddress.trim() || null,
  addressMode: form.addressMode,
  addressTemplate: form.addressMode === 'template' ? form.addressTemplate.trim() : undefined,
  startAddress: form.addressMode === 'range' ? form.startAddress.trim() : undefined,
  endAddress: form.addressMode === 'range' ? form.endAddress.trim() : undefined,
  ports: form.ports.trim(),
  durationSeconds: form.durationSeconds,
  concurrency: form.concurrency,
  skipExisting: form.skipExisting,
})

const parseIpv4 = (value: string): number[] | null => {
  const parts = value.trim().split('.')
  if (parts.length !== 4) {
    return null
  }
  const octets: number[] = []
  for (const part of parts) {
    if (!/^\d{1,3}$/.test(part)) {
      return null
    }
    const octet = Number(part)
    if (octet < 0 || octet > 255) {
      return null
    }
    octets.push(octet)
  }
  return octets
}

const isMulticast = (octets: number[]) => octets[0] >= 224 && octets[0] <= 239

const parseOctetPart = (value: string): [number, number] | null => {
  const trimmed = value.trim()
  if (trimmed.startsWith('{') && trimmed.endsWith('}')) {
    const match = /^\{(\d{1,3})-(\d{1,3})\}$/.exec(trimmed)
    if (!match) {
      return null
    }
    const start = Number(match[1])
    const end = Number(match[2])
    if (start > end || start < 0 || end > 255) {
      return null
    }
    return [start, end]
  }
  if (!/^\d{1,3}$/.test(trimmed)) {
    return null
  }
  const valueNumber = Number(trimmed)
  return valueNumber >= 0 && valueNumber <= 255 ? [valueNumber, valueNumber] : null
}

const parsePorts = (text: string): number[] | null => {
  const tokens = text.trim().split(/[,;\s]+/).filter(Boolean)
  if (tokens.length === 0) {
    return null
  }
  const ports = new Set<number>()
  for (const token of tokens) {
    const rangeMatch = /^(\d+)-(\d+)$/.exec(token)
    if (rangeMatch) {
      const start = Number(rangeMatch[1])
      const end = Number(rangeMatch[2])
      if (start < 1 || end > 65535 || start > end) {
        return null
      }
      if (ports.size + (end - start + 1) > 32) {
        return null
      }
      for (let port = start; port <= end; port += 1) {
        ports.add(port)
      }
      continue
    }
    if (!/^\d+$/.test(token)) {
      return null
    }
    const port = Number(token)
    if (port < 1 || port > 65535 || ports.size >= 32) {
      return null
    }
    ports.add(port)
  }
  return [...ports]
}

export type MulticastScanEstimate = {
  count: number
  seconds: number
  error?: string
}

export const estimateMulticastScanTargets = (request: MulticastScanRequest): MulticastScanEstimate => {
  const ports = parsePorts(request.ports)
  if (!ports) {
    return { count: 0, seconds: 0, error: '端口格式无效，请填写 5000 或 8000-8010' }
  }

  let addressCount = 0
  if (request.addressMode === 'range') {
    const start = parseIpv4(request.startAddress ?? '')
    const end = parseIpv4(request.endAddress ?? '')
    if (!start || !end) {
      return { count: 0, seconds: 0, error: '起始地址和结束地址必须是 IPv4 地址' }
    }
    if (!isMulticast(start) || !isMulticast(end)) {
      return { count: 0, seconds: 0, error: '组播地址必须在 224.0.0.0-239.255.255.255 范围内' }
    }
    const startValue = ((start[0] << 24) | (start[1] << 16) | (start[2] << 8) | start[3]) >>> 0
    const endValue = ((end[0] << 24) | (end[1] << 16) | (end[2] << 8) | end[3]) >>> 0
    if (startValue > endValue) {
      return { count: 0, seconds: 0, error: '起始地址不能大于结束地址' }
    }
    addressCount = endValue - startValue + 1
  } else {
    const parts = (request.addressTemplate ?? '').trim().split('.')
    if (parts.length !== 4) {
      return { count: 0, seconds: 0, error: '地址模板必须包含四段，例如 239.1.{1-254}.1' }
    }
    const first = parseOctetPart(parts[0])
    const second = parseOctetPart(parts[1])
    if (!first || !second || first[0] !== first[1] || second[0] !== second[1]) {
      return { count: 0, seconds: 0, error: '地址模板前两段必须为固定数字' }
    }
    if (first[0] < 224 || first[0] > 239) {
      return { count: 0, seconds: 0, error: '组播地址必须在 224.0.0.0-239.255.255.255 范围内' }
    }
    const third = parseOctetPart(parts[2])
    const fourth = parseOctetPart(parts[3])
    if (!third || !fourth) {
      return { count: 0, seconds: 0, error: '地址模板后两段必须是 0-255 的数字或 {起始-结束} 范围' }
    }
    addressCount = (third[1] - third[0] + 1) * (fourth[1] - fourth[0] + 1)
  }

  if (addressCount > 4096) {
    return { count: 0, seconds: 0, error: '地址数量超过上限 4096' }
  }
  const count = addressCount * ports.length
  if (count > 8192) {
    return { count: 0, seconds: 0, error: '扫描目标过多，最多支持 8192 个目标' }
  }
  const concurrency = Math.max(1, request.concurrency)
  const seconds = Math.ceil(count / concurrency) * request.durationSeconds
  return { count, seconds }
}

export const parseMulticastUrl = (url: string): { group: string; port: number } | null => {
  const match = /^(?:rtp|udp):\/\/@?([^:/?#]+):(\d+)/i.exec(url.trim())
  if (!match) {
    return null
  }
  const group = match[1].trim()
  const port = Number(match[2])
  if (!parseIpv4(group) || port < 1 || port > 65535) {
    return null
  }
  return { group, port }
}

export const findChannelForResult = (
  result: MulticastScanResult,
  channels: readonly ChannelConfig[],
): ChannelConfig | null => {
  if (result.existingChannelId != null) {
    const byId = channels.find((channel) => channel.id === result.existingChannelId)
    if (byId) {
      return byId
    }
  }
  return channels.find((channel) => {
    const parsed = parseMulticastUrl(channel.url)
    return parsed?.group === result.groupAddress && parsed.port === result.port
  }) ?? null
}

export const resultDisplayName = (result: MulticastScanResult) =>
  result.serviceName?.trim() || `${result.groupAddress}:${result.port}`

export const formatResultTracks = (tracks: MulticastScanResult['videoTracks']) => {
  const labels = [...new Set(tracks.map((track) => track.label.trim()).filter(Boolean))]
  return labels.length > 0 ? labels.join(' / ') : '未识别'
}

export const resultToProbe = (result: MulticastScanResult): ChannelProbeResult => ({
  channelId: -1,
  accessible: true,
  videoTracks: result.videoTracks,
  audioTracks: result.audioTracks,
  resolution: result.resolution ?? undefined,
  bitrateKbps: result.bitrateKbps ?? undefined,
  videoBitrateKbps: result.videoBitrateKbps,
  audioBitrateKbps: result.audioBitrateKbps,
  tsVerdict: result.tsVerdict,
  errorCount: result.errorCount,
  warningCount: result.warningCount,
  checkedAt: result.foundAt,
  elapsedSeconds: result.elapsedSeconds,
})

export const scanStatusLabel = (snapshot: MulticastScanSnapshot | null) => {
  if (!snapshot) return '加载中'
  if (snapshot.status === 'scanning') return snapshot.stopping ? '正在停止' : '扫描中'
  switch (snapshot.status) {
    case 'completed':
      return '已完成'
    case 'stopped':
      return '已停止'
    case 'failed':
      return '失败'
    default:
      return '未开始'
  }
}

export const formatScanDuration = (seconds: number) => {
  if (!Number.isFinite(seconds) || seconds < 0) {
    return '—'
  }
  if (seconds < 60) {
    return `${Math.ceil(seconds)} 秒`
  }
  const minutes = Math.floor(seconds / 60)
  const remaining = Math.ceil(seconds % 60)
  return remaining > 0 ? `${minutes} 分 ${remaining} 秒` : `${minutes} 分钟`
}
