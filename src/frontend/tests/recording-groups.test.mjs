import assert from 'node:assert/strict'
import test from 'node:test'
import { recordingRows } from '../src/features/recordings/recording-groups.ts'

const original = { taskId: 1, fileName: '节目.ts', fileSizeBytes: 188, recordedDurationSeconds: 4 }
const retry = { ...original, taskId: 3, retryRootTaskId: 1, fileSizeBytes: 376, recordedDurationEstimated: true }
const other = { ...original, taskId: 2 }
const unlinked = { ...original, taskId: null }

test('only expanded retry files appear as rows, retaining filtered order and independent files', () => {
  const files = [retry, other, unlinked, original]
  const [group, ...collapsed] = recordingRows(files, [])
  assert.deepEqual(collapsed, [other, unlinked])
  assert.equal(group.bytes, 564)
  assert.equal(group.seconds, 8)
  assert.equal(group.estimated, true)
  assert.deepEqual(recordingRows(files, [1]).slice(1), [retry, original, other, unlinked])
})

test('summaries exclude filtered files and distinguish unknown duration from zero', () => {
  const unknown = { ...retry, recordedDurationSeconds: null }
  const empty = { ...retry, taskId: 4, fileSizeBytes: 0, recordedDurationSeconds: 0, recordedDurationEstimated: false }
  const [group] = recordingRows([unknown, empty], [])
  assert.equal(group.bytes, 376)
  assert.equal(group.unknown, 1)
  assert.equal(group.seconds, 0)
  assert.equal(group.estimated, false)
  assert.deepEqual(recordingRows([original], []), [original])
})
