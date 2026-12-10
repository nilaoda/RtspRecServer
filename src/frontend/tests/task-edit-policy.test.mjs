import assert from 'node:assert/strict'
import test from 'node:test'

import { canEditTaskEndTime, canEditTaskTime } from '../src/features/tasks/task-edit-policy.ts'

test('pending tasks allow full editing while recording tasks only allow eligible end-time edits', () => {
  assert.equal(canEditTaskTime('Pending'), true)
  assert.equal(canEditTaskEndTime('Pending', false, false), true)

  assert.equal(canEditTaskTime('Recording'), false)
  assert.equal(canEditTaskEndTime('Recording', false, true), true)
  assert.equal(canEditTaskEndTime('Recording', true, false), false)
})

test('terminal tasks cannot edit times or names', () => {
  for (const status of ['Completed', 'Failed', 'Stopped']) {
    assert.equal(canEditTaskTime(status), false)
    assert.equal(canEditTaskEndTime(status, false, true), false)
  }
})
