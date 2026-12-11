import assert from 'node:assert/strict'
import test from 'node:test'

import { toLocalIsoString } from '../src/features/shared/format.ts'
import {
  compareTaskTimes,
  getTaskCopyRtspOptions,
  getTaskFormInitialValues,
  resolveTaskCopyChannel,
  serializeTaskFormTime,
} from '../src/features/tasks/task-form-values.ts'

const makeTask = (overrides = {}) => ({
  id: 12,
  channelId: 4,
  channelName: 'CCTV-1',
  channelSourceKey: 'source-a',
  taskName: 'Playback_CCTV-1_20261208.ts',
  displayName: '晚间新闻',
  isLive: false,
  isHls: false,
  isLookback: true,
  startTime: '2026-12-08T19:00:00.1234567+08:00',
  endTime: '2026-12-08T20:00:00.9876543+08:00',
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
    channelName: task.channelName,
    channelSourceKey: task.channelSourceKey,
    startTime: new Date(task.startTime),
    endTime: new Date(task.endTime),
    originalStartTime: task.startTime,
    originalEndTime: task.endTime,
    taskName: task.displayName,
    isLookback: true,
    preferRtspLiveRecording: false,
    allowRtspPlaybackExtension: true,
  })
})

test('falls back to task name and leaves missing source identity and RTSP overrides unset', () => {
  const task = makeTask({
    channelSourceKey: null,
    displayName: '  ',
    isLookback: undefined,
    preferRtspLiveRecording: null,
    allowRtspPlaybackExtension: undefined,
  })

  assert.deepEqual(getTaskFormInitialValues(task), {
    channelId: task.channelId,
    channelName: task.channelName,
    startTime: new Date(task.startTime),
    endTime: new Date(task.endTime),
    originalStartTime: task.startTime,
    originalEndTime: task.endTime,
    taskName: task.taskName,
    isLookback: false,
  })
})

const channel = { id: 4, name: 'CCTV-1', url: 'rtsp://example.test/stream', sourceKey: 'source-a' }

test('only preselects a historical channel when both its ID and source key still match', () => {
  const original = getTaskFormInitialValues(makeTask())
  const resolve = (channels, values = original) => resolveTaskCopyChannel(channels, values.channelId, values.channelSourceKey)

  assert.equal(resolve([{ ...channel, id: 5 }, channel]), channel)
  assert.equal(resolve([{ ...channel, sourceKey: 'replaced' }]), undefined)
  assert.equal(resolve([{ ...channel, id: 5 }]), undefined)
  assert.equal(resolve([]), undefined)
  assert.equal(resolve([channel], getTaskFormInitialValues(makeTask({ channelSourceKey: undefined }))), undefined)
  assert.equal(resolve([{ ...channel, sourceKey: ' ' }], { ...original, channelSourceKey: ' ' }), undefined)
})

test('must reselect a manual choice if the local list changes its source before submitting', () => {
  const selected = { ...channel, id: 9, sourceKey: 'manual-source' }
  const refreshed = { ...selected, url: 'rtsp://example.test/replaced', sourceKey: 'manual-source-v2' }

  assert.equal(resolveTaskCopyChannel([selected], String(selected.id), selected.sourceKey), selected)
  assert.equal(resolveTaskCopyChannel([refreshed], String(selected.id), selected.sourceKey), undefined)
  assert.equal(resolveTaskCopyChannel([refreshed], String(refreshed.id), refreshed.sourceKey), refreshed)
})

test('copies both explicit false options for matching ordinary and Huawei RTSP without global defaults', () => {
  const original = getTaskFormInitialValues(makeTask({ allowRtspPlaybackExtension: false }))
  for (const url of [channel.url, 'rtsp://example.test/PLTV/stream']) {
    assert.deepEqual(getTaskCopyRtspOptions(original, { ...channel, url }, null), {
      preferRtspLiveRecording: false,
      allowRtspPlaybackExtension: false,
    })
  }
})

test('uses the selected source policy after a change or manual selection from an unverified task', () => {
  const original = getTaskFormInitialValues(makeTask({ allowRtspPlaybackExtension: false }))
  const legacy = { ...original, channelSourceKey: undefined }
  const defaults = { preferRtspLiveRecording: true, allowRtspPlaybackExtension: true }
  const otherHuawei = { ...channel, url: 'rtsp://example.test/tvod/other', sourceKey: 'source-b' }

  assert.deepEqual(getTaskCopyRtspOptions(original, otherHuawei, defaults), defaults)
  assert.deepEqual(getTaskCopyRtspOptions(original, otherHuawei, null), {})
  assert.deepEqual(getTaskCopyRtspOptions(original, { ...channel, id: 5 }, defaults), {})
  assert.deepEqual(getTaskCopyRtspOptions(original, { ...channel, url: 'https://example.test/stream' }, defaults), {})
  assert.deepEqual(getTaskCopyRtspOptions(legacy, channel, defaults), {})
  assert.deepEqual(getTaskCopyRtspOptions(original, otherHuawei, defaults, { preferRtspLiveRecording: false }), {
    preferRtspLiveRecording: false,
    allowRtspPlaybackExtension: true,
  })
})

test('preserves original offset and ticks for untouched times, even if the picker shows only seconds', () => {
  const { startTime, endTime } = makeTask()
  const editedEnd = new Date(Date.parse(endTime) + 60_000)
  const displayedStart = new Date(startTime)
  displayedStart.setMilliseconds(0)

  assert.equal(serializeTaskFormTime(new Date(startTime), startTime), startTime)
  assert.equal(serializeTaskFormTime(displayedStart, startTime), startTime)
  assert.equal(serializeTaskFormTime(editedEnd, endTime), toLocalIsoString(editedEnd))
  assert.ok(compareTaskTimes('2026-12-08T11:00:00.1234568Z', startTime) > 0)
  assert.equal(compareTaskTimes('2026-12-08T11:00:00.1234567Z', startTime), 0)
})
