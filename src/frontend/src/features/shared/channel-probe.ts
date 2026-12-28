import type { ChannelProbeResult } from '../../types'

const formatBitrate = (kbps?: number) => {
  if (!kbps || kbps <= 0) {
    return null
  }
  return kbps >= 1000 ? `${(kbps / 1000).toFixed(1)} Mbps` : `${Math.round(kbps)} kbps`
}

export const formatProbeBitrate = (kbps?: number) => formatBitrate(kbps) ?? '码率未识别'

export const formatProbeVideoBitrate = (kbps?: number | null) => formatBitrate(kbps ?? undefined) ?? '—'

export const formatProbeAudioBitrate = (kbps?: number | null) => formatBitrate(kbps ?? undefined) ?? '—'

export const formatProbeBitrateSummary = (probe?: ChannelProbeResult) => {
  const video = formatBitrate(probe?.videoBitrateKbps ?? undefined)
  const audio = formatBitrate(probe?.audioBitrateKbps ?? undefined)
  if (video || audio) {
    return [video, audio].filter(Boolean).join(' / ')
  }
  return formatBitrate(probe?.bitrateKbps)
}

export type ChannelCodecSummaryLines = {
  codec: string
  details: string | null
}

export const formatChannelCodecSummaryLines = (probe?: ChannelProbeResult): ChannelCodecSummaryLines | null => {
  if (!probe || !probe.accessible) {
    return null
  }

  const uniqueLabels = (tracks: ChannelProbeResult['videoTracks']) =>
    [...new Set(tracks.map((track) => track.label).filter(Boolean))]

  const codec = [...uniqueLabels(probe.videoTracks), ...uniqueLabels(probe.audioTracks)].join(' / ')
  const details = [
    probe.resolution?.trim(),
    formatProbeBitrateSummary(probe),
  ].filter(Boolean).join(' · ') || null
  return {
    codec: codec || '编码未识别',
    details,
  }
}

export const formatChannelCodecSummary = (probe?: ChannelProbeResult) => {
  const lines = formatChannelCodecSummaryLines(probe)
  if (!lines) {
    return null
  }
  return [lines.codec, lines.details].filter(Boolean).join(' · ')
}
