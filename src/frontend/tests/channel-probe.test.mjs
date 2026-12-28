import assert from 'node:assert/strict'
import test from 'node:test'

import {
  formatChannelCodecSummary,
  formatChannelCodecSummaryLines,
  formatProbeAudioBitrate,
  formatProbeVideoBitrate,
} from '../src/features/shared/channel-probe.ts'

test('channel summary includes resolution when available', () => {
  const probe = {
    accessible: true,
    videoTracks: [{ pid: 256, label: 'H.264' }],
    audioTracks: [{ pid: 257, label: 'AAC' }],
    resolution: '1920×1080p',
    bitrateKbps: 4800,
    videoBitrateKbps: 4500,
    audioBitrateKbps: 192,
  }

  assert.equal(
    formatChannelCodecSummary(probe),
    'H.264 / AAC · 1920×1080p · 4.5 Mbps / 192 kbps',
  )
  assert.equal(
    formatChannelCodecSummary({ ...probe, resolution: undefined }),
    'H.264 / AAC · 4.5 Mbps / 192 kbps',
  )
  assert.equal(
    formatChannelCodecSummary({ ...probe, videoBitrateKbps: undefined, audioBitrateKbps: undefined }),
    'H.264 / AAC · 1920×1080p · 4.8 Mbps',
  )
  assert.equal(formatChannelCodecSummary({ accessible: false }), null)
})

test('splits channel summary into codec and detail lines, including dual audio tracks', () => {
  const probe = {
    accessible: true,
    videoTracks: [{ pid: 256, label: 'H.264' }],
    audioTracks: [{ pid: 257, label: 'AAC' }, { pid: 258, label: 'AC-3' }],
    resolution: '1920×1080p',
    bitrateKbps: 4800,
    videoBitrateKbps: 4500,
    audioBitrateKbps: 192,
  }

  assert.deepEqual(formatChannelCodecSummaryLines(probe), {
    codec: 'H.264 / AAC / AC-3',
    details: '1920×1080p · 4.5 Mbps / 192 kbps',
  })
  assert.deepEqual(formatChannelCodecSummaryLines({ ...probe, resolution: undefined }), {
    codec: 'H.264 / AAC / AC-3',
    details: '4.5 Mbps / 192 kbps',
  })
  assert.equal(formatChannelCodecSummaryLines({ accessible: false }), null)
})

test('formats optional video and audio bitrate', () => {
  assert.equal(formatProbeVideoBitrate(8700), '8.7 Mbps')
  assert.equal(formatProbeVideoBitrate(undefined), '—')
  assert.equal(formatProbeAudioBitrate(192), '192 kbps')
  assert.equal(formatProbeAudioBitrate(1536), '1.5 Mbps')
  assert.equal(formatProbeAudioBitrate(undefined), '—')
  assert.equal(formatProbeAudioBitrate(null), '—')
})
