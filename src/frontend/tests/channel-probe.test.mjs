import assert from 'node:assert/strict'
import test from 'node:test'

import { formatChannelCodecSummary } from '../src/features/shared/channel-probe.ts'

test('channel summary includes resolution when available', () => {
  const probe = {
    accessible: true,
    videoTracks: [{ pid: 256, label: 'H.264' }],
    audioTracks: [{ pid: 257, label: 'AAC' }],
    resolution: '1920×1080p',
    bitrateKbps: 4500,
  }

  assert.equal(formatChannelCodecSummary(probe), 'H.264 / AAC · 1920×1080p · 4.5 Mbps')
  assert.equal(
    formatChannelCodecSummary({ ...probe, resolution: undefined }),
    'H.264 / AAC · 4.5 Mbps',
  )
  assert.equal(formatChannelCodecSummary({ accessible: false }), null)
})
