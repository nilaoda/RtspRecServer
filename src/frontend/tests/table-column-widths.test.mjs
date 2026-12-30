import assert from 'node:assert/strict'
import test from 'node:test'

import {
  clampColumnWidth,
  clearColumnWidthOverrides,
  parseColumnWidthOverrides,
  parseTablePreferences,
  resolveColumnWidths,
  resolveTableLayout,
} from '../src/components/ui/table-column-widths.ts'

const columns = [
  { id: 'select', width: 40 },
  { id: 'name', width: 160, grow: true, resize: { min: 100, max: 400 } },
  { id: 'url', hideable: true, collapsePriority: 2, width: 240, grow: true, resize: { min: 180, max: 800 } },
]

test('table preferences cannot hide required or unknown columns', () => {
  const stored = '{"hidden":["select","name","url","obsolete","url"],"compact":true}'
  assert.deepEqual(parseTablePreferences(stored, columns), { hidden: ['url'], shown: [], compact: true })
  const defaults = { hidden: [], shown: [], compact: false }
  assert.deepEqual(parseTablePreferences('{"hidden":"url","compact":"true"}', columns), defaults)
  assert.deepEqual(parseTablePreferences('{invalid', columns), defaults)
})

test('hidden columns do not affect width allocation or lose their saved widths', () => {
  const overrides = parseColumnWidthOverrides('{"url":350}', columns)
  const visible = columns.filter(column => column.id !== 'url')
  assert.deepEqual(resolveColumnWidths(visible, 400, overrides), { select: 40, name: 360 })
  assert.equal(resolveColumnWidths(columns, 400, overrides).url, 350)
})

test('safely restores saved widths for known resizable columns only', () => {
  const stored = '{"select":60,"name":42,"url":1000,"obsolete":200}'
  assert.deepEqual(parseColumnWidthOverrides(stored, columns), { name: 100, url: 800 })
  assert.deepEqual(parseColumnWidthOverrides('{"name":"200","url":-1}', columns), {})
  assert.deepEqual(parseColumnWidthOverrides('{invalid', columns), {})
  assert.deepEqual(parseColumnWidthOverrides('[]', columns), {})
})

test('a committed manual width takes priority when allocating remaining space', () => {
  const defaults = resolveColumnWidths(columns, 540, {})
  assert.deepEqual(defaults, { select: 40, name: 200, url: 300 })
  assert.deepEqual(resolveColumnWidths(columns, 540, { name: 260 }), { select: 40, name: 260, url: 240 })
  assert.equal(clampColumnWidth(columns[1], 25), 100)
  assert.equal(clampColumnWidth(columns[1], 500), 400)
})

test('shrink to readable minima before folding by priority, then restore as space returns', () => {
  const responsive = [
    columns[0],
    { ...columns[1], autoMin: 120 },
    columns[2],
    { id: 'protocol', width: 60, hideable: true, collapsePriority: 1 },
    { id: 'actions', width: 80 },
  ]
  const preferences = parseTablePreferences(null, responsive)
  const layout = width => resolveTableLayout(responsive, width, preferences, {})
  assert.deepEqual(layout(0).visibleColumns, responsive)
  assert.deepEqual(layout(480).widths, { select: 40, name: 120, url: 180, protocol: 60, actions: 80 })
  assert.deepEqual([...layout(479).autoHidden], ['protocol'])
  assert.deepEqual(layout(200).widths, { select: 40, name: 120, actions: 80 })
  assert.deepEqual(layout(600).visibleColumns, responsive)
  assert.deepEqual(preferences, { hidden: [], shown: [], compact: false })
})

test('horizontal scroll keeps flexible columns at readable widths instead of folding', () => {
  const scrollable = [
    columns[0],
    { ...columns[1], autoMin: 120 },
    { ...columns[2], autoMin: 180 },
    { id: 'protocol', width: 60, hideable: true, collapsePriority: 1 },
    { id: 'actions', width: 80 },
  ]
  const preferences = parseTablePreferences(null, scrollable)
  const layout = resolveTableLayout(scrollable, 300, preferences, {}, true)
  assert.deepEqual([...layout.autoHidden], [])
  assert.deepEqual(layout.widths, { select: 40, name: 120, url: 180, protocol: 60, actions: 80 })
})

test('manual visibility and saved widths override folding, but manual hiding wins', () => {
  const shown = parseTablePreferences('{"shown":["url","name","obsolete"]}', columns)
  assert.deepEqual(shown.shown, ['url'])
  assert.deepEqual(resolveTableLayout(columns, 220, shown, {}).widths, { select: 40, name: 100, url: 180 })
  const defaults = parseTablePreferences(null, columns)
  const overrides = { url: 350 }
  assert.equal(resolveTableLayout(columns, 220, defaults, overrides).widths.url, 350)
  const hidden = parseTablePreferences('{"hidden":["url"],"shown":["url"]}', columns)
  assert.deepEqual(hidden.shown, [])
  assert.deepEqual(resolveTableLayout(columns, 400, hidden, overrides).widths, { select: 40, name: 360 })
  assert.deepEqual([...resolveTableLayout(columns, 220, defaults, {}).autoHidden], ['url'])
})

test('fills remaining width when grow columns are manually sized', () => {
  const columnsWithActions = [
    { id: 'select', width: 40 },
    { id: 'name', width: 200, grow: true, resize: { min: 100, max: 600 } },
    { id: 'channel', width: 140, grow: true, resize: { min: 100, max: 480 } },
    { id: 'actions', width: 80 },
  ]
  const defaults = resolveColumnWidths(columnsWithActions, 800, {})
  assert.deepEqual(defaults, { select: 40, name: 400, channel: 280, actions: 80 })
  const fixedName = resolveColumnWidths(columnsWithActions, 800, { name: 200 })
  assert.deepEqual(fixedName, { select: 40, name: 200, channel: 480, actions: 80 })
  const fixedBoth = resolveColumnWidths(columnsWithActions, 800, { name: 200, channel: 200 })
  assert.deepEqual(fixedBoth, { select: 40, name: 200, channel: 200, actions: 360 })
})

test('reset removes only the requested override or all overrides for this table', () => {
  const overrides = { name: 260, url: 350 }
  assert.deepEqual(clearColumnWidthOverrides(overrides, 'name'), { url: 350 })
  assert.deepEqual(clearColumnWidthOverrides(overrides), {})
  assert.deepEqual(overrides, { name: 260, url: 350 })
})
