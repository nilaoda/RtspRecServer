import assert from 'node:assert/strict'
import test from 'node:test'

import { getRecordedDurationMs, getRecordingBitrateKbps } from '../src/features/shared/recording-task.ts'

test('HLS live rate waits for a full cycle and lookback keeps download throughput', () => {
  const task = { status: 'Recording', isHls: true, isLive: true, startedAt: new Date(0).toISOString(), bytesWritten: 9_400_000 }
  assert.equal(getRecordingBitrateKbps(task, 1000), 0)
  assert.equal(getRecordingBitrateKbps({ ...task, currentBitrateKbps: 37_600 }, 1000), 37_600)
  assert.equal(getRecordingBitrateKbps({ ...task, isLive: false }, 1000), 75_200)
})

test('HLS lookback duration uses PCR instead of download time', () => {
  const task = { status: 'Recording', isHls: true, isLive: false, bytesWritten: 1000 }
  const duration = (overrides) => getRecordedDurationMs({ ...task, ...overrides }, 65_000, 0, NaN)

  assert.equal(duration({ pcrElapsedSeconds: 137 }), 137_000)
  assert.equal(duration({ pcrElapsedSeconds: 0 }), 0)
  assert.equal(duration({}), null)
  assert.equal(duration({ isLive: true }), 65_000)
})
