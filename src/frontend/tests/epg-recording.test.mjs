import assert from 'node:assert/strict'
import test from 'node:test'

import { matchRecordingChannel } from '../src/features/epg/lib/recording.ts'

test('matches channel names with square-bracket separators without matching adjacent channel numbers', () => {
  const first = { id: 1, name: 'CCTV-1', url: 'rtsp://example.invalid/channel-1' }
  const twelfth = { id: 12, name: 'CCTV-12', url: 'rtsp://example.invalid/channel-12' }

  assert.strictEqual(matchRecordingChannel('CCTV[1] HD', [twelfth, first]), first)
  assert.strictEqual(matchRecordingChannel('CCTV[1] HD', [twelfth]), null)
})
