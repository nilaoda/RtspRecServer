import assert from 'node:assert/strict'
import test from 'node:test'
import { receptionNotice, rtpLossAfterStartup } from '../src/features/tasks/ts-display.ts'

import {
  formatBitrateKbps,
  formatPlannedDuration,
  formatTaskBytes,
  taskTimeDisplay,
} from '../src/features/tasks/task-display.ts'

test('distinguishes startup loss, later loss and historical totals without timing', () => {
  const check = { verdict: 'pass', startupContinuityGaps: 16, udpReception: { rtpMissingPackets: 21 } }
  assert.equal(receptionNotice(check), null)
  assert.equal(rtpLossAfterStartup(check.udpReception), null)
  check.udpReception.startupRtpMissingPackets = 21
  assert.equal(receptionNotice(check), null)
  assert.equal(rtpLossAfterStartup(check.udpReception), 0)
  check.udpReception.rtpMissingPackets++
  assert.equal(rtpLossAfterStartup(check.udpReception), 1)
  assert.equal(receptionNotice(check), 'RTP 丢包')
  assert.equal(receptionNotice({ verdict: 'pass', udpReception: { fecRecoveredPackets: 1 } }), null)
})

test('formats bitrate with decimal Mbps threshold', () => {
  assert.equal(formatBitrateKbps(0), '--')
  assert.equal(formatBitrateKbps(999.9), '999.9 kbps')
  assert.equal(formatBitrateKbps(1000), '1.0 Mbps')
  assert.equal(formatBitrateKbps(53032), '53.0 Mbps')
})

test('formats task bytes and planned duration compactly', () => {
  assert.equal(formatTaskBytes(0), '--')
  assert.equal(formatTaskBytes(512 * 1024), '512.00 KB')
  assert.equal(formatTaskBytes(473.27 * 1024 ** 2), '473 MB')
  assert.equal(formatTaskBytes(1.55 * 1024 ** 3), '1.55 GB')
  assert.equal(formatPlannedDuration(60 * 60 * 1000), '1 小时')
  assert.equal(formatPlannedDuration(90 * 60 * 1000), '1 小时 30 分钟')
  assert.equal(formatPlannedDuration(45 * 60 * 1000), '45 分钟')
})

test('labels today only for same-day tasks and makes other dates explicit', () => {
  const now = new Date(2026, 11, 30, 14, 30).getTime()
  const morning = new Date(2026, 11, 30, 9, 5).getTime()
  const noon = new Date(2026, 11, 30, 10, 15).getTime()
  assert.deepEqual(taskTimeDisplay(morning, noon, now), {
    first: '09:05 – 10:15',
    second: '今天',
    crossDay: false,
  })

  const yesterdayStart = new Date(2026, 11, 29, 23, 30).getTime()
  const yesterdayEnd = new Date(2026, 11, 30, 0, 30).getTime()
  assert.deepEqual(taskTimeDisplay(yesterdayStart, yesterdayEnd, now), {
    first: '23:30 – 00:30',
    second: '12-29 → 12-30 跨日',
    crossDay: true,
  })

  const oldStart = new Date(2026, 0, 2, 8, 0).getTime()
  const oldEnd = new Date(2026, 0, 2, 9, 0).getTime()
  assert.equal(taskTimeDisplay(oldStart, oldEnd, now).second, '01-02')
})
