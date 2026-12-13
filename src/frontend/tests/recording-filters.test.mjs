import test from 'node:test'
import assert from 'node:assert/strict'
import { filterRecordings, initialFilters } from '../src/features/recordings/recording-filters.ts'

const now = new Date('2026-04-01T12:00:00')
const records = [
  { fileName: 'A.ts', recordedAt: '2026-03-08T00:00:00', fileSizeBytes: 0 },
  { fileName: 'B.ts', recordedAt: '2026-03-08T23:59:59', fileSizeBytes: 10 * 1024 * 1024, taskId: 2 },
  { fileName: 'C.ts', recordedAt: '2026-03-09T00:00:00', fileSizeBytes: 1 },
]
const names = (filters, order = 'newest') => filterRecordings(records, { ...initialFilters, ...filters }, order, now)
  .map(record => record.fileName)

test('单日和日期范围均使用本地日期，包含截止日但不含次日零点', () => {
  assert.deepEqual(names({ start: '2026-03-08' }), ['B.ts', 'A.ts'])
  assert.deepEqual(names({ dateMode: 'range', start: '2026-03-07', end: '2026-03-08' }, 'oldest'), ['A.ts', 'B.ts'])
  assert.deepEqual(names({ dateMode: 'range', start: '2026-03-09', end: '2026-03-08' }), [])
})

test('清理条件可组合并按大小排序，零字节与非空小文件互斥', () => {
  assert.deepEqual(names({ dateMode: '7', unlinked: true }, 'largest'), ['C.ts', 'A.ts'])
  assert.deepEqual(names({ dateMode: '30' }), [])
  assert.deepEqual(names({ size: 'zero', query: 'a' }), ['A.ts'])
  assert.deepEqual(names({ size: 'small' }), ['C.ts'])
  assert.deepEqual(names({}, 'smallest'), ['A.ts', 'C.ts', 'B.ts'])
})
