import assert from 'node:assert/strict'
import test from 'node:test'

import { canPlayChannel, findCurrentProgram, getPlayerCodecMeta } from '../src/features/player/lib.ts'
import { autoCanvasLimit, needsSoftwareVideo } from '../src/features/player/decoder.ts'
import { VideoStreamScanner, parseH264Sps } from '../src/features/player/stream-probe.ts'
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

function bitStringToBytes(bits) {
  const padded = bits.padEnd(Math.ceil(bits.length / 8) * 8, '0')
  const bytes = new Uint8Array(padded.length / 8)
  for (let i = 0; i < bytes.length; i++) {
    bytes[i] = Number.parseInt(padded.slice(i * 8, i * 8 + 8), 2)
  }
  return bytes
}

function ueBits(value) {
  const binary = (value + 1).toString(2)
  return '0'.repeat(binary.length - 1) + binary
}

function makeSps(interlaced) {
  return bitStringToBytes(
    '01000010' + '00000000' + '00011111' +
    ueBits(0) + ueBits(0) + ueBits(0) + ueBits(0) + ueBits(0) +
    '0' + ueBits(0) + ueBits(0) +
    (interlaced ? '0' : '1') +
    (interlaced ? '0' : '') + '0' + '0' + '1',
  )
}

function makeVideoPacket(sps, pid = 256) {
  const packet = new Uint8Array(188).fill(0xff)
  packet[0] = 0x47
  packet[1] = 0x40 | ((pid >> 8) & 0x1f)
  packet[2] = pid & 0xff
  packet[3] = 0x10
  const payload = [0, 0, 1, 0xe0, 0, 0, 0x80, 0, 0, 0, 0, 0, 1, 0x67, ...sps]
  packet.set(payload, 4)
  return packet
}

test('parses H.264 SPS resolution and scan type from TS stream bytes', () => {
  assert.deepEqual(parseH264Sps(makeSps(true)), { width: 16, height: 32, progressive: false })
  assert.deepEqual(parseH264Sps(makeSps(false)), { width: 16, height: 16, progressive: true })

  const scanner = new VideoStreamScanner(256, 'h264')
  assert.deepEqual(scanner.push(makeVideoPacket(makeSps(true))), { width: 16, height: 32, progressive: false })

  const progressiveScanner = new VideoStreamScanner(256, 'h264')
  assert.deepEqual(progressiveScanner.push(makeVideoPacket(makeSps(false))), { width: 16, height: 16, progressive: true })
})

test('limits the WASM canvas by physical picture width, excluding letterboxing', () => {
  assert.equal(autoCanvasLimit(0, 720, 2), undefined)
  assert.equal(autoCanvasLimit(640, 400, 2), 1280)
  assert.equal(autoCanvasLimit(1920, 360, 2), 1280)
  assert.equal(autoCanvasLimit(641, 400, 2), 1920)
  assert.equal(autoCanvasLimit(1280, 720, 2), 1920)
  assert.equal(autoCanvasLimit(1440, 900, 2), Infinity)
})

test('routes interlaced H.264 to software decoding for auto deinterlacing', () => {
  assert.equal(needsSoftwareVideo('h264', true, false), false)
  assert.equal(needsSoftwareVideo('h264', true, true), true)
  assert.equal(needsSoftwareVideo('h264', false, false), true)
  assert.equal(needsSoftwareVideo('hevc', true, true), false)
  assert.equal(needsSoftwareVideo('mpeg2video', true, false), true)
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

test('uses original TS codecs and scan info in overlay metadata', () => {
  assert.deepEqual(
    getPlayerCodecMeta(
      undefined,
      { width: 1920, height: 1080, fps: 25, videoCodec: 'avc1.640028', audioCodec: 'mp4a.40.2' },
      { videoCodec: 'H.264', audioCodec: 'AC-3', width: 1920, height: 1080, scan: 'i' },
    ),
    {
      codec: 'H.264 / AC-3',
      resolution: '1920×1080',
      scan: '隔行 (i)',
      bitrate: undefined,
      videoBitrate: undefined,
      audioBitrate: undefined,
      fps: '25fps',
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
