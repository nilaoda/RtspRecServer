import assert from 'node:assert/strict'
import test from 'node:test'

import { matchRecordingChannel } from '../src/features/epg/lib/recording.ts'
import { isDefinitelyLiveOnlySource, isHuaweiRtspSource } from '../src/features/shared/recording-source.ts'

const liveOnlySources = [
  ' \tRtP://239.1.1.1:1234 \n',
  'udp://239.1.1.1:1234',
  'http://proxy.example/rtp/239.1.1.1:1234',
  ' \tHtTpS://proxy.example/nested/UdP/239.1.1.1:1234?starttime=20260101000000 \n',
]

const otherSources = [
  'https://media.example/live/channel.m3u8',
  ' http://media.example/live/channel.m3u8?starttime=20260101000000&endtime=20260101010000 ',
  'HTTPS://media.example/live/channel.m3u8?playseek=20260101000000-20260101010000',
  'http://media.example/live/channel.m3u8?next=/rtp/239.1.1.1:1234',
  'https://media.example/live/channel.m3u8#/rtp/239.1.1.1:1234',
  'https://rtp.example/live/channel.m3u8',
  'http://media.example/udp',
  'http://media.example/udpxy/channel.m3u8',
  'http://media.example/rtp.m3u8',
  'rtsp://media.example/udp/239.1.1.1:1234',
  'ftp://media.example/udp/239.1.1.1:1234',
  '/udp/239.1.1.1:1234',
  'not a url',
  '',
]

test('recognizes Huawei RTSP sources that expose task option controls', () => {
  assert.equal(isHuaweiRtspSource(' RTSP://host/pLtV/channel '), true)
  assert.equal(isHuaweiRtspSource('rtsp://host/TVOD/channel'), true)
  for (const source of ['rtsp://host/live', 'https://host/PLTV/channel.m3u8', 'udp://host/PLTV/channel', 'rtp://host/TVOD/channel']) {
    assert.equal(isHuaweiRtspSource(source), false, source)
  }
})

test('only definite live sources are excluded from catch-up', () => {
  for (const [expected, sources] of [[true, liveOnlySources], [false, otherSources]]) {
    for (const source of sources) {
      assert.strictEqual(isDefinitelyLiveOnlySource(source), expected, JSON.stringify(source))
    }
  }
})

test('filters live-only channels before matching duplicate names', () => {
  const udp = { id: 1, name: 'CCTV-1', url: 'udp://239.1.1.1:1234' }
  const udpxy = { id: 2, name: 'CCTV-1', url: 'http://proxy.example/udp/239.1.1.1:1234?starttime=20260101000000' }
  const hls = { id: 3, name: 'CCTV-1', url: 'https://media.example/live/channel.m3u8' }
  const channels = [udp, udpxy, hls]
  const eligible = channels.filter((channel) => !isDefinitelyLiveOnlySource(channel.url))

  assert.strictEqual(matchRecordingChannel('CCTV-1', channels), udp)
  assert.deepStrictEqual(eligible, [hls])
  assert.strictEqual(matchRecordingChannel('CCTV-1', eligible), hls)
  const eligibleWithoutHls = channels.slice(0, 2).filter((channel) => !isDefinitelyLiveOnlySource(channel.url))
  assert.strictEqual(matchRecordingChannel('CCTV-1', eligibleWithoutHls), null)
})
