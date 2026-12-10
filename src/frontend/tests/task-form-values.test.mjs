import assert from 'node:assert/strict'
import test from 'node:test'

import { getTaskFormInitialValues } from '../src/features/tasks/task-form-values.ts'

const makeTask = (overrides = {}) => ({
  id: 12,
  channelId: 4,
  channelName: 'CCTV-1',
  taskName: 'Playback_CCTV-1_20261208.ts',
  displayName: '晚间新闻',
  isLive: false,
  isHls: true,
  isLookback: true,
  startTime: '2026-12-08T19:00:00+08:00',
  endTime: '2026-12-08T20:00:00+08:00',
  status: 'Completed',
  bytesWritten: 1024,
  filePath: '/records/Playback_CCTV-1_20261208.ts',
  preferRtspLiveRecording: false,
  allowRtspPlaybackExtension: true,
  timerId: 99,
  autoRecRuleId: 21,
  ...overrides,
})

test('maps completed task creation parameters without copying runtime metadata', () => {
  const task = makeTask()
  const values = getTaskFormInitialValues(task)

  assert.deepEqual(values, {
    channelId: task.channelId,
    startTime: new Date(task.startTime),
    endTime: new Date(task.endTime),
    taskName: task.displayName,
    isLookback: true,
    preferRtspLiveRecording: false,
    allowRtspPlaybackExtension: true,
  })
})

test('falls back to task name and leaves missing RTSP overrides unset', () => {
  const task = makeTask({
    displayName: '  ',
    isLookback: undefined,
    preferRtspLiveRecording: null,
    allowRtspPlaybackExtension: undefined,
  })

  assert.deepEqual(getTaskFormInitialValues(task), {
    channelId: task.channelId,
    startTime: new Date(task.startTime),
    endTime: new Date(task.endTime),
    taskName: task.taskName,
    isLookback: false,
  })
})
