import assert from 'node:assert/strict'
import test from 'node:test'

import {
  clampColumnWidth,
  clearColumnWidthOverrides,
  parseColumnWidthOverrides,
  resolveColumnWidths,
} from '../src/components/ui/table-column-widths.ts'

const columns = [
  { id: 'select', width: 40 },
  { id: 'name', width: 160, grow: true, resize: { min: 100, max: 400 } },
  { id: 'url', width: 240, grow: true, resize: { min: 180, max: 800 } },
]

test('safely restores saved widths for known resizable columns only', () => {
  const stored = '{"select":60,"name":42,"url":1000,"obsolete":200}'
  assert.deepEqual(parseColumnWidthOverrides(stored, columns), { name: 100, url: 800 })
  assert.deepEqual(parseColumnWidthOverrides('{"name":"200","url":-1}', columns), {})
  assert.deepEqual(parseColumnWidthOverrides('{invalid', columns), {})
  assert.deepEqual(parseColumnWidthOverrides('[]', columns), {})
})

test('resizing one column leaves its neighbours at their existing widths', () => {
  const defaults = resolveColumnWidths(columns, 540, {})
  assert.deepEqual(defaults, { select: 40, name: 200, url: 300 })
  assert.deepEqual(resolveColumnWidths(columns, 540, { name: 260 }), { ...defaults, name: 260 })
  assert.equal(clampColumnWidth(columns[1], 25), 100)
  assert.equal(clampColumnWidth(columns[1], 500), 400)
})

test('reset removes only the requested override or all overrides for this table', () => {
  const overrides = { name: 260, url: 350 }
  assert.deepEqual(clearColumnWidthOverrides(overrides, 'name'), { url: 350 })
  assert.deepEqual(clearColumnWidthOverrides(overrides), {})
  assert.deepEqual(overrides, { name: 260, url: 350 })
})
