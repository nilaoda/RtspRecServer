import assert from 'node:assert/strict'
import test from 'node:test'

import { getRecordedDurationMs } from '../src/features/shared/recording-task.ts'

test('HLS lookback duration uses PCR instead of download time', () => {
  const task = { status: 'Recording', isHls: true, isLive: false, bytesWritten: 1000 }
  const duration = (overrides) => getRecordedDurationMs({ ...task, ...overrides }, 65_000, 0, NaN)

  assert.equal(duration({ pcrElapsedSeconds: 137 }), 137_000)
  assert.equal(duration({ pcrElapsedSeconds: 0 }), 0)
  assert.equal(duration({}), null)
  assert.equal(duration({ isLive: true }), 65_000)
})
