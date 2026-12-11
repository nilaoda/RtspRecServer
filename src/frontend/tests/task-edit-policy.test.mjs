import assert from 'node:assert/strict'
import test from 'node:test'

import { toLocalIsoString } from '../src/features/shared/format.ts'
import {
  canEditTaskEndTime,
  canEditTaskTime,
  createTaskEditorSession,
  prepareTaskEdit,
  saveTaskEditorSession,
  updateTaskEditorSession,
} from '../src/features/tasks/task-edit-policy.ts'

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

const now = Date.parse('2026-12-11T12:00:00Z')
const makeTask = (overrides = {}) => ({
  id: 12,
  status: 'Pending',
  displayName: '晚间新闻',
  isLive: false,
  isHls: true,
  startTime: '2026-12-08T19:00:00.1234567+08:00',
  endTime: '2026-12-08T20:00:00.7654321+08:00',
  ...overrides,
})

test('renaming a pending task sends no times, even after an updated schedule was pushed', () => {
  const task = makeTask({ isLive: true, autoRecRuleId: 5 })
  const editor = createTaskEditorSession(task, 'time')
  assert.deepEqual(prepareTaskEdit(editor, task, now), { kind: 'unchanged' })

  editor.displayName = '  新名称  '
  const latest = { ...task, startTime: '2026-12-12T19:00:00+08:00', endTime: '2026-12-12T20:00:00+08:00' }
  assert.deepEqual(prepareTaskEdit(editor, latest, now), { kind: 'time', payload: { displayName: '新名称' } })
})

test('a pending historical playback edit sends only the changed time and the two exact expectations', () => {
  const task = makeTask()
  const editor = createTaskEditorSession(task, 'time')
  editor.startTime = new Date('2026-12-08T19:05:00+08:00')
  const latest = { ...task, endTime: '2026-12-08T20:10:00+08:00' }

  assert.deepEqual(prepareTaskEdit(editor, latest, now), {
    kind: 'time',
    payload: {
      startTime: toLocalIsoString(editor.startTime),
      expectedStartTime: task.startTime,
      expectedEndTime: task.endTime,
    },
  })
  assert.deepEqual(prepareTaskEdit(editor, { ...latest, isLive: true }, now), {
    kind: 'invalid', message: '结束时间必须晚于当前时间',
  })
})

test('validates the serialized end time against the precise unchanged start', () => {
  const task = makeTask()
  const editor = createTaskEditorSession(task, 'time')
  editor.endTime = new Date('2026-12-08T19:00:00.999+08:00')
  assert.ok(editor.endTime > editor.startTime)
  assert.deepEqual(prepareTaskEdit(editor, task, now), { kind: 'invalid', message: '结束时间必须大于开始时间' })
})

test('end-time editor keeps its pending-only guard and optimistic expectations', () => {
  const playback = makeTask({ isLive: true, isLookback: true })
  const editor = createTaskEditorSession(playback, 'end')
  assert.deepEqual(prepareTaskEdit(editor, playback, now), { kind: 'unchanged' })

  editor.endTime = new Date('2026-12-08T20:05:00+08:00')
  assert.deepEqual(prepareTaskEdit(editor, playback, now), {
    kind: 'end',
    payload: {
      endTime: toLocalIsoString(editor.endTime),
      pendingOnly: true,
      expectedStartTime: playback.startTime,
      expectedEndTime: playback.endTime,
    },
  })

  const recording = { ...playback, status: 'Recording', isHls: false, isLive: false, canExtendRtspPlayback: false }
  const activeEditor = createTaskEditorSession(recording, 'end')
  activeEditor.endTime = editor.endTime
  assert.deepEqual(prepareTaskEdit(activeEditor, recording, now), {
    kind: 'invalid', message: '该 RTSP 回放任务录制中只能缩短，不能延长',
  })
  activeEditor.endTime = new Date('2026-12-08T19:55:00+08:00')
  assert.equal(prepareTaskEdit(activeEditor, recording, now).payload.pendingOnly, false)
})

for (const mode of ['time', 'end']) {
  for (const result of ['saved', 'conflict', 'failed', 'throws']) {
    test(`an old ${mode} request (${result}) cannot close or reset a reopened editor`, async () => {
      const task = makeTask()
      const initial = createTaskEditorSession(task, mode)
      let current = initial
      const setEditor = (update) => { current = update(current) }
      const oldRequest = Promise.withResolvers()
      const oldSave = saveTaskEditorSession(setEditor, initial.token, () => oldRequest.promise)
      assert.equal(current.saving, true)

      updateTaskEditorSession(setEditor, initial.token, () => null)
      current = createTaskEditorSession(task, mode)
      assert.notEqual(current.token, initial.token)
      const newRequest = Promise.withResolvers()
      const newSave = saveTaskEditorSession(setEditor, current.token, () => newRequest.promise)
      const savingSession = current

      if (result === 'throws') oldRequest.reject(new Error('stale failure'))
      else oldRequest.resolve(result)
      await oldSave
      assert.equal(current, savingSession)
      assert.equal(current.saving, true)
      assert.equal(current.saveError, undefined)

      newRequest.resolve('saved')
      await newSave
      assert.equal(current, null)
    })
  }
}
