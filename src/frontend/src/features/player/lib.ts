import type { ChannelConfig, ChannelProbeResult } from '../../types'
import type { CurrentProgramInfo } from '../epg/types/epg'
import { channelNameKey, namesRelated } from '../epg/lib/recording.ts'

export const canPlayChannel = (channel: ChannelConfig) =>
  /^(rtsp|rtp|udp|https?):\/\//i.test(channel.url.trim())

export const channelPlaybackPath = (channelId: number) => `/api/channels/${channelId}/play.ts`

export type RecordingPlaybackInfo = {
  fileName: string
  fileSizeBytes: number
  durationSeconds?: number | null
}

export type RuntimeMediaInfo = {
  width?: number
  height?: number
  fps?: number
  profile?: string
  videoCodec?: string
  audioCodec?: string
  scan?: 'p' | 'i' | null
}

export type PlayerCodecMeta = {
  codec?: string
  resolution?: string
  scan?: string
  bitrate?: string
  videoBitrate?: string
  audioBitrate?: string
  fps?: string
}

const uniqueTrackLabels = (tracks?: ChannelProbeResult['videoTracks']) =>
  [...new Set((tracks ?? []).map((track) => track.label.trim()).filter(Boolean))]

const formatBitrate = (kbps?: number) => {
  if (!kbps || kbps <= 0) {
    return null
  }
  return kbps >= 1000 ? `${(kbps / 1000).toFixed(1)} Mbps` : `${Math.round(kbps)} kbps`
}

const runtimeCodecName = (codec?: string) => {
  if (!codec) {
    return null
  }
  if (/^avc1/i.test(codec)) return 'H.264'
  if (/^(hvc1|hev1)/i.test(codec)) return 'HEVC'
  if (/^mp4a\.40/i.test(codec)) return 'AAC'
  if (codec === 'mp3') return 'MP2/MP3'
  if (codec === 'ac-3' || codec === 'ec-3') return codec.toUpperCase()
  return codec
}

export const getPlayerCodecMeta = (
  probe?: ChannelProbeResult,
  runtime?: RuntimeMediaInfo,
  streamInfo?: RuntimeMediaInfo,
): PlayerCodecMeta => {
  const video = uniqueTrackLabels(probe?.videoTracks).join(' / ')
  const audio = uniqueTrackLabels(probe?.audioTracks).join(' / ')
  const streamCodec = [streamInfo?.videoCodec, streamInfo?.audioCodec]
    .map(value => value?.trim())
    .filter(Boolean)
    .join(' / ')
  const codec = streamCodec || [
    video || runtimeCodecName(runtime?.videoCodec),
    audio || runtimeCodecName(runtime?.audioCodec),
  ].filter(Boolean).join(' / ') || undefined

  const streamResolution =
    streamInfo?.width && streamInfo?.height ? `${streamInfo.width}×${streamInfo.height}` : undefined
  const runtimeResolution =
    runtime?.width && runtime?.height ? `${runtime.width}×${runtime.height}` : undefined
  const probeResolution = probe?.resolution?.trim()
  const resolutionMatch = /^(\d+×\d+)([pi])$/i.exec(probeResolution ?? '')
  const resolution = streamResolution ?? (resolutionMatch ? resolutionMatch[1] : (probeResolution || runtimeResolution))
  const scanCode = streamInfo?.scan ?? resolutionMatch?.[2]?.toLowerCase() ?? runtime?.scan ?? undefined
  const scan = scanCode === 'i'
    ? '隔行 (i)'
    : scanCode === 'p'
      ? '逐行 (p)'
      : undefined
  const bitrate = formatBitrate(probe?.bitrateKbps) ?? undefined
  const videoBitrate = formatBitrate(probe?.videoBitrateKbps ?? undefined) ?? undefined
  const audioBitrate = formatBitrate(probe?.audioBitrateKbps ?? undefined) ?? undefined
  const fps = runtime?.fps && Number.isFinite(runtime.fps)
    ? `${Math.round(runtime.fps)}fps`
    : undefined

  return { codec, resolution, scan, bitrate, videoBitrate, audioBitrate, fps }
}

/**
 * 按频道名匹配当前 EPG 节目。优先归一化后的精确匹配，其次兼容画质/编码/别名后缀。
 */
export const findCurrentProgram = (
  channelName: string,
  programs: readonly CurrentProgramInfo[],
): CurrentProgramInfo | null => {
  const target = channelNameKey(channelName)
  if (!target) {
    return null
  }

  let related: CurrentProgramInfo | null = null
  for (const item of programs) {
    if (channelNameKey(item.channelName) === target) {
      return item
    }
    if (!related && namesRelated(channelName, item.channelName)) {
      related = item
    }
  }
  return related
}
