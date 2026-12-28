import assert from 'node:assert/strict'
import test from 'node:test'

import { canPlayChannel, findCurrentProgram, getPlayerCodecMeta } from '../src/features/player/lib.ts'
import { alignRecordingOffset, recordingOffsetForTime } from '../src/features/player/recording-loader.ts'

test('accepts only protocols supported by the channel playback proxy', () => {
  const channel = (url) => ({ id: 1, name: 'DEMO-1', url })
  assert.equal(canPlayChannel(channel('rtsp://example.invalid/live')), true)
  assert.equal(canPlayChannel(channel('rtp://239.1.1.1:8000')), true)
  assert.equal(canPlayChannel(channel('udp://@239.1.1.1:8000')), true)
  assert.equal(canPlayChannel(channel('http://example.invalid/live.ts')), true)
  assert.equal(canPlayChannel(channel('https://example.invalid/live.ts')), true)
  assert.equal(canPlayChannel(channel('rtmps://example.invalid/live')), false)
  assert.equal(canPlayChannel(channel('')), false)
})

test('builds codec meta from probe and runtime fallbacks', () => {
  const probe = {
    channelId: 1,
    accessible: true,
    videoTracks: [{ pid: 256, label: 'H.264' }],
    audioTracks: [{ pid: 257, label: 'MP2' }],
    resolution: '1920×1080i',
    bitrateKbps: 8908.69,
    videoBitrateKbps: 8700,
    audioBitrateKbps: 192,
    tsVerdict: 'pass',
    errorCount: 0,
    warningCount: 0,
    checkedAt: '2026-01-01T00:00:00Z',
    elapsedSeconds: 5,
  }

  assert.deepEqual(getPlayerCodecMeta(probe, { fps: 25 }), {
    codec: 'H.264 / MP2',
    resolution: '1920×1080',
    scan: '隔行 (i)',
    bitrate: '8.9 Mbps',
    videoBitrate: '8.7 Mbps',
    audioBitrate: '192 kbps',
    fps: '25fps',
  })

  assert.deepEqual(
    getPlayerCodecMeta(undefined, {
      width: 3840,
      height: 2160,
      fps: 50,
      videoCodec: 'hvc1.1.6.L153.B0',
      audioCodec: 'mp4a.40.2',
    }),
    {
      codec: 'HEVC / AAC',
      resolution: '3840×2160',
      scan: undefined,
      bitrate: undefined,
      videoBitrate: undefined,
      audioBitrate: undefined,
      fps: '50fps',
    },
  )
})

test('matches current EPG program for a channel name with quality suffix', () => {
  const program = {
    id: 'demo-program',
    title: '示例节目',
    startTime: new Date('2026-01-01T20:00:00+08:00'),
    endTime: new Date('2026-01-01T21:00:00+08:00'),
    category: '',
  }
  const programs = [
    {
      channelId: 'demo-1',
      channelName: '示例卫视',
      program,
      startTime: program.startTime,
      endTime: program.endTime,
    },
    {
      channelId: 'demo-2',
      channelName: 'DEMO-5+',
      program,
      startTime: program.startTime,
      endTime: program.endTime,
    },
  ]

  assert.equal(findCurrentProgram('示例卫视4K超高清', programs)?.channelId, 'demo-1')
  assert.equal(findCurrentProgram('DEMO5plus', programs)?.channelId, 'demo-2')
  assert.equal(findCurrentProgram('DEMO-5', programs), null)
  assert.equal(findCurrentProgram('', programs), null)
})

test('aligns recording offsets to TS packets and maps playback time to file offset', () => {
  assert.equal(alignRecordingOffset(0, 1000), 0)
  assert.equal(alignRecordingOffset(-1, 1000), 0)
  assert.equal(alignRecordingOffset(200, 1000), 188)
  assert.equal(alignRecordingOffset(999, 1000), 940)
  assert.equal(recordingOffsetForTime(0, 10, 1000), 0)
  assert.equal(recordingOffsetForTime(5, 10, 1000), 376)
  assert.equal(recordingOffsetForTime(10, 10, 1000), 940)
  assert.equal(recordingOffsetForTime(20, 10, 1000), 940)
  assert.equal(recordingOffsetForTime(5, 0, 1000), 0)
})
