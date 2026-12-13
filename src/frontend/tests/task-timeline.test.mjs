import assert from 'node:assert/strict'
import test from 'node:test'
import { timelineDay, timelineEntries } from '../src/features/tasks/task-timeline.ts'

const now = new Date('2026-03-08T12:00:00')
const day = timelineDay(null, now)
const live = { id: 1, startTime: '2026-03-07T23:00:00', endTime: '2026-03-08T01:00:00', isLive: true, status: 1 }

test('时间轴按本地日历裁剪跨午夜任务，排除与边界相接的任务', () => {
  assert.equal(day.previous, '2026-03-07')
  assert.equal(day.next, '2026-03-09')
  assert.equal(day.until, new Date(2026, 2, 9).getTime())
  assert.equal(timelineDay('2026-02-30', now).date, day.date)
  const entries = timelineEntries([
    live, { ...live, endTime: '2026-03-08T00:00:00' },
    { ...live, startTime: '2026-03-09T00:00:00', endTime: '2026-03-09T01:00:00' },
    { ...live, isSkipped: true }, { ...live, status: 'Stopped' },
  ], day, now.getTime()).entries
  assert.deepEqual(entries, [{ task: live, start: day.from, end: Date.parse(live.endTime) }])
})

test('历史回看下载只在今天单列，不占用原节目所在日的时间条', () => {
  const playback = { ...live, isLive: false, endTime: '2026-03-07T23:45:00' }
  assert.deepEqual(timelineEntries([playback], day, now.getTime()), { entries: [], catchups: [playback] })
  const yesterday = timelineDay(day.previous, now)
  assert.deepEqual(timelineEntries([playback], yesterday, now.getTime()), { entries: [], catchups: [] })
})
