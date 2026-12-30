import assert from 'node:assert/strict'
import test from 'node:test'

import {
  buildMulticastScanRequest,
  defaultMulticastScanForm,
  estimateMulticastScanTargets,
  findChannelForResult,
  formatResultTracks,
  parseMulticastUrl,
  resultDisplayName,
  resultToProbe,
} from '../src/features/multicast-scan/lib.ts'

test('estimates template targets including third-octet ranges and port ranges', () => {
  const request = buildMulticastScanRequest({
    ...defaultMulticastScanForm,
    addressMode: 'template',
    addressTemplate: '239.1.{1-3}.1',
    ports: '5000,5002-5003',
    durationSeconds: 3,
    concurrency: 2,
  })

  assert.deepEqual(estimateMulticastScanTargets(request), { count: 9, seconds: 15 })
})

test('estimates range targets and rejects invalid input', () => {
  const request = buildMulticastScanRequest({
    ...defaultMulticastScanForm,
    addressMode: 'range',
    startAddress: '239.1.1.1',
    endAddress: '239.1.1.3',
    ports: '5000',
  })
  assert.equal(estimateMulticastScanTargets(request).count, 3)

  assert.ok(estimateMulticastScanTargets({ ...request, startAddress: '192.168.1.1' }).error)
  assert.ok(estimateMulticastScanTargets({ ...request, ports: '0' }).error)
  assert.ok(estimateMulticastScanTargets({
    ...request,
    addressMode: 'template',
    addressTemplate: '239.1.{1-254}.{1-254}',
  }).error)
})

test('parses multicast urls and matches existing channels by group and port', () => {
  assert.deepEqual(parseMulticastUrl('rtp://239.1.1.1:8000?localaddr=192.0.2.10'), {
    group: '239.1.1.1',
    port: 8000,
  })
  assert.deepEqual(parseMulticastUrl('rtp://239.1.1.1:8000?fec=8002'), {
    group: '239.1.1.1',
    port: 8000,
  })
  assert.deepEqual(parseMulticastUrl('rtp://239.1.1.1:8000?localaddr=192.0.2.10&fec=8002'), {
    group: '239.1.1.1',
    port: 8000,
  })
  assert.deepEqual(parseMulticastUrl('udp://@239.1.1.2:9000'), {
    group: '239.1.1.2',
    port: 9000,
  })
  assert.equal(parseMulticastUrl('http://example.com/live.ts'), null)

  const result = {
    id: '239.1.1.1-8000',
    groupAddress: '239.1.1.1',
    port: 8000,
    protocol: 'rtp',
    url: 'rtp://239.1.1.1:8000',
    serviceName: 'DEMO Channel',
    providerName: 'DEMO Provider',
    programNumber: 1,
    resolution: '1920×1080p',
    bitrateKbps: 4800,
    videoBitrateKbps: 4500,
    audioBitrateKbps: 192,
    videoTracks: [{ pid: 256, label: 'H.264' }],
    audioTracks: [{ pid: 257, label: 'AAC' }],
    tsVerdict: 'pass',
    errorCount: 0,
    warningCount: 0,
    packetCount: 100,
    elapsedSeconds: 1,
    foundAt: '2026-12-28T00:00:00Z',
  }
  const channel = { id: 7, name: 'DEMO', url: 'rtp://239.1.1.1:8000?localaddr=192.0.2.10' }
  assert.equal(findChannelForResult(result, [channel])?.id, 7)
  assert.equal(findChannelForResult(result, [
    { id: 8, name: 'DEMO-FEC', url: 'rtp://239.1.1.1:8000?fec=8002' },
  ])?.id, 8)
  assert.equal(findChannelForResult(result, [
    { id: 9, name: 'DEMO-BOTH', url: 'rtp://239.1.1.1:8000?localaddr=192.0.2.10&fec=8002' },
  ])?.id, 9)
  assert.equal(findChannelForResult(result, [
    { id: 10, name: 'OTHER-PORT', url: 'rtp://239.1.1.1:8001?fec=8003' },
  ]), null)
  assert.equal(resultDisplayName(result), 'DEMO Channel')
  assert.equal(resultDisplayName({ ...result, serviceName: null }), '239.1.1.1:8000')
  assert.equal(formatResultTracks(result.videoTracks), 'H.264')
  assert.equal(formatResultTracks([]), '未识别')
  assert.equal(resultToProbe(result).resolution, '1920×1080p')
})
