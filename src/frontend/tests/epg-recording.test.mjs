import assert from 'node:assert/strict'
import test from 'node:test'

import { matchRecordingChannel, namesRelated } from '../src/features/epg/lib/recording.ts'

test('matches channel names with square-bracket separators without matching adjacent channel numbers', () => {
  const first = { id: 1, name: 'DEMO-1', url: 'rtsp://example.invalid/channel-1' }
  const twelfth = { id: 12, name: 'DEMO-12', url: 'rtsp://example.invalid/channel-12' }

  assert.strictEqual(matchRecordingChannel('DEMO[1] HD', [twelfth, first]), first)
  assert.strictEqual(matchRecordingChannel('DEMO[1] HD', [twelfth]), null)
})

test('treats 4K, 8K and ultra-HD variants as quality suffixes of the same channel', () => {
  assert.strictEqual(namesRelated('示例卫视4K', '示例卫视'), true)
  assert.strictEqual(namesRelated('示例卫视4K超高清', '示例卫视'), true)
  assert.strictEqual(namesRelated('示例卫视HD', '示例卫视'), true)
  assert.strictEqual(namesRelated('示例卫视超高清', '示例卫视'), true)
  const channels = [
    { id: 1, name: '示例卫视HD', url: 'rtsp://example.invalid/hd' },
    { id: 2, name: '示例卫视4K', url: 'rtsp://example.invalid/4k' },
  ]
  assert.notStrictEqual(matchRecordingChannel('示例卫视', channels), null)
  assert.strictEqual(channels.every(channel => namesRelated(channel.name, '示例卫视')), true)
})

test('keeps standalone 4K and 8K channel names distinct', () => {
  assert.strictEqual(namesRelated('DEMO-4K', 'DEMO-4'), false)
  assert.strictEqual(namesRelated('DEMO-4K', 'DEMO-8K'), false)
  assert.strictEqual(namesRelated('DEMO-4K超高清', 'DEMO-4K'), true)
  assert.strictEqual(namesRelated('DEMO-16(4K)', 'DEMO-16'), true)
  assert.strictEqual(namesRelated('DEMO-5+', 'DEMO-5'), false)
  assert.strictEqual(namesRelated('DEMO-5+ 主频道', 'DEMO-5+'), true)
  assert.strictEqual(namesRelated('DEMO8K', 'DEMO8'), false)
})

test('treats codec tags as quality variants', () => {
  assert.strictEqual(namesRelated('示例卫视（AVS2）', '示例卫视'), true)
  assert.strictEqual(namesRelated('示例卫视[AVS2]高清', '示例卫视'), true)
  assert.strictEqual(namesRelated('示例卫视（HEVC）', '示例卫视'), true)
  assert.strictEqual(namesRelated('DEMO-1 H.265', 'DEMO1'), true)
  assert.strictEqual(namesRelated('DEMO-4K（AVS2）', 'DEMO-4K'), true)
  assert.strictEqual(matchRecordingChannel('示例卫视', [
    { id: 1, name: '示例卫视（AVS2）', url: 'rtsp://example.invalid/avs2' },
  ])?.id, 1)
})

test('normalizes fullwidth signs, plus spellings and frame-rate markers', () => {
  assert.strictEqual(namesRelated('DEMO-5＋', 'DEMO5+'), true)
  assert.strictEqual(namesRelated('DEMO-5＋', 'DEMO5plus'), true)
  assert.strictEqual(namesRelated('DEMO-5＋', 'DEMO5PLUS'), true)
  assert.strictEqual(namesRelated('DEMO-5 (AVS+)', 'DEMO5'), true)
  assert.strictEqual(namesRelated('示例卫视4K超高清（50P）', '示例卫视'), true)
  assert.strictEqual(namesRelated('DEMO示例卫视', '示例卫视'), true)
})
