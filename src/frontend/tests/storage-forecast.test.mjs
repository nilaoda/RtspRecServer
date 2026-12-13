import assert from 'node:assert/strict'
import test from 'node:test'

import {
  estimateDraftBytes, forecastStorage, formatRecordingTime, indexBitrates, thresholdBytes,
} from '../src/features/shared/storage-forecast.ts'

const hour = 3_600_000
const now = Date.UTC(2026, 11, 10)
const time = offset => new Date(now + offset * hour).toISOString()
const rates = indexBitrates([{ channelId: 1, channelSourceKey: 'source', bitrateKbps: 8000 }])
const live = {
  channelId: 1, channelSourceKey: 'source', isLive: true, status: 'Pending',
  startTime: time(-1), endTime: time(1), bytesWritten: 0,
}

test('forecast clips live writers to 24 hours and marks unmatched sources instead of assuming zero', () => {
  const changed = { ...live, channelSourceKey: 'other' }
  assert.deepEqual(forecastStorage([changed], rates, now), { addedBytes: null, missing: 1 })
  assert.deepEqual(forecastStorage([
    { ...live, status: 1, bytesWritten: 2000 }, { ...live, startTime: time(23), endTime: time(25) },
    changed, { ...live, channelId: 2 }, { ...live, isSkipped: true }, { ...live, status: 'Completed' },
    { ...changed, startTime: time(24), endTime: time(25) },
  ], rates, now), { addedBytes: 7_200_000_000, missing: 2 })
})

test('past playback uses media time and deducts downloaded bytes once, never using download speed', () => {
  const playback = { ...live, isLive: false, startTime: time(-2), endTime: time(-1) }
  const running = { ...playback, status: 'Recording', bytesWritten: 900_000_000, currentBitrateKbps: 60_000 }
  assert.equal(forecastStorage([playback], rates, now).addedBytes, 3_600_000_000)
  assert.equal(forecastStorage([running], rates, now).addedBytes, 2_700_000_000)
  assert.equal(forecastStorage([running], new Map(), now).addedBytes, null)
  assert.equal(forecastStorage([{ ...running, pcrElapsedSeconds: 1800 }], rates, now).addedBytes, 900_000_000)
})

test('draft estimates distinguish live from HLS catch-up and honor the full requested duration', () => {
  const channel = { id: 1, sourceKey: 'source', url: 'udp://239.0.0.1:1234' }
  const estimate = url => estimateDraftBytes({ ...channel, url }, now - hour, now + hour, now, false, rates)
  assert.equal(estimate(channel.url), 3_600_000_000)
  assert.equal(estimate('https://example.com/channel.m3u8'), 7_200_000_000)
  assert.equal(estimateDraftBytes(channel, now, now + 26 * hour, now, false, rates), 93_600_000_000)
})

test('recording time uses SI bitrate and the default threshold is capped at 20 GiB', () => {
  const gib = 1024 ** 3
  assert.equal(formatRecordingTime(3_600_000_000, 8000), '1 小时 0 分钟')
  assert.equal(formatRecordingTime(gib, 0), '未知')
  assert.equal(thresholdBytes(100 * gib, null), 10 * gib)
  assert.equal(thresholdBytes(500 * gib, null), 20 * gib)
  assert.equal(thresholdBytes(100 * gib, 15), 15 * gib)
})
