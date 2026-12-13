import assert from 'node:assert/strict'
import test from 'node:test'

import { canLocateRecording, canUseRecording } from '../src/features/tasks/task-actions.ts'

const recording = { status: 'Completed', filePath: '/recordings/task.ts', bytesWritten: 188 }

test('finished tasks can use partial recordings, including failed and stopped tasks', () => {
  for (const status of ['Completed', 'Failed', 'Stopped', 2, 3, 4]) {
    assert.equal(canUseRecording({ ...recording, status }), true)
  }
})

test('active, skipped and empty tasks have no media actions', () => {
  assert.equal(canUseRecording({ ...recording, status: 'Pending' }), false)
  assert.equal(canUseRecording({ ...recording, status: 1 }), false)
  assert.equal(canUseRecording({ ...recording, isSkipped: true }), false)
  assert.equal(canUseRecording({ ...recording, filePath: undefined }), false)
  assert.equal(canUseRecording({ ...recording, filePath: '  ' }), false)
  assert.equal(canUseRecording({ ...recording, status: 'Failed', bytesWritten: 0 }), false)
  assert.equal(canUseRecording({ ...recording, bytesWritten: -1 }), false)
})

test('locating a finished recording requires a path, not playable bytes', () => {
  assert.equal(canLocateRecording({ ...recording, status: 'Failed', bytesWritten: 0 }), true)
  assert.equal(canLocateRecording({ ...recording, status: 'Recording' }), false)
  assert.equal(canLocateRecording({ ...recording, isSkipped: true }), false)
  assert.equal(canLocateRecording({ ...recording, filePath: ' ' }), false)
})
