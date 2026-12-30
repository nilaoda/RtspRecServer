export type TableColumnWidth = {
  id: string
  label?: string
  hideable?: boolean
  // 默认隐藏的可选列，在用户于列设置中手动勾选后显示。
  defaultHidden?: boolean
  width: number
  grow?: boolean
  resize?: { min: number; max: number }
  // 自动压缩可留出比手动拖动下限更多的阅读空间。
  autoMin?: number
  // 只自动折叠显式指定优先级的可隐藏列，数字小的先折叠。
  collapsePriority?: number
}

export type TableColumnWidthOverrides = Partial<Record<string, number>>

export type TablePreferences = { hidden: string[]; shown: string[]; compact: boolean }

export function parseTablePreferences(stored: string | null, columns: readonly TableColumnWidth[]): TablePreferences {
  const defaults: TablePreferences = { hidden: [], shown: [], compact: false }
  if (!stored) return defaults

  try {
    const parsed: unknown = JSON.parse(stored)
    if (!parsed || typeof parsed !== 'object') return defaults

    const hidden = 'hidden' in parsed && Array.isArray(parsed.hidden) ? parsed.hidden : []
    const shown = 'shown' in parsed && Array.isArray(parsed.shown) ? parsed.shown : []
    const hideable = columns.filter(column => column.hideable).map(column => column.id)
    return {
      hidden: hideable.filter(id => hidden.includes(id)),
      shown: hideable.filter(id => shown.includes(id) && !hidden.includes(id)),
      compact: 'compact' in parsed && parsed.compact === true,
    }
  } catch {
    return defaults
  }
}

export function clampColumnWidth(column: TableColumnWidth, width: number): number {
  if (!column.resize) return column.width
  return Math.max(column.resize.min, Math.min(column.resize.max, Math.round(width)))
}

export function parseColumnWidthOverrides(
  stored: string | null,
  columns: readonly TableColumnWidth[],
): TableColumnWidthOverrides {
  if (!stored) return {}

  try {
    const parsed: unknown = JSON.parse(stored)
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {}

    const candidates = parsed as Record<string, unknown>
    const overrides: TableColumnWidthOverrides = {}
    for (const column of columns) {
      const width = candidates[column.id]
      if (column.resize && typeof width === 'number' && Number.isFinite(width) && width > 0) {
        overrides[column.id] = clampColumnWidth(column, width)
      }
    }
    return overrides
  } catch {
    return {}
  }
}

function minimumWidth(column: TableColumnWidth, overrides: TableColumnWidthOverrides) {
  return overrides[column.id] ?? column.autoMin ?? column.resize?.min ?? column.width
}

export function resolveTableLayout(
  columns: readonly TableColumnWidth[],
  availableWidth: number,
  preferences: TablePreferences,
  overrides: TableColumnWidthOverrides,
  horizontalScroll = false,
) {
  const enabled = columns.filter(column => {
    if (!column.hideable) return true
    if (preferences.hidden.includes(column.id)) return false
    return !column.defaultHidden || preferences.shown.includes(column.id)
  })
  const autoHidden = new Set<string>()
  let minimum = enabled.reduce((sum, column) => sum + minimumWidth(column, overrides), 0)

  // 首次测量前或移动端表格被隐藏时，宽度为 0 不代表空间不足。
  if (!horizontalScroll && availableWidth > 0 && minimum > availableWidth) {
    const candidates = enabled.filter(column =>
      column.hideable && column.collapsePriority !== undefined &&
      !preferences.shown.includes(column.id) && overrides[column.id] === undefined,
    ).sort((a, b) => a.collapsePriority! - b.collapsePriority!)

    for (const column of candidates) {
      autoHidden.add(column.id)
      minimum -= minimumWidth(column, overrides)
      if (minimum <= availableWidth) break
    }
  }

  const visibleColumns = enabled.filter(column => !autoHidden.has(column.id))
  const widths = resolveColumnWidths(visibleColumns, availableWidth, overrides)
  return { visibleColumns, autoHidden, widths }
}

export function resolveColumnWidths(
  columns: readonly TableColumnWidth[],
  availableWidth: number,
  overrides: TableColumnWidthOverrides,
): Record<string, number> {
  const widths: Record<string, number> = {}
  let remaining = Math.floor(availableWidth)
  for (const column of columns) {
    widths[column.id] = overrides[column.id] ?? column.width
    remaining -= widths[column.id]
  }
  if (availableWidth <= 0 || remaining === 0) return widths

  // 缩小时按可压缩空间分摊，放大时按默认宽度分摊。手调列不参与两者。
  const shrinking = remaining < 0
  const flexible = columns.filter(column => column.resize && overrides[column.id] === undefined)
  const weighted = flexible.map(column => {
    const room = shrinking ? column.width - minimumWidth(column, overrides) : column.resize!.max - column.width
    const weight = shrinking ? room : column.grow ? column.width : 0
    return { column, room, weight }
  }).filter(item => item.weight > 0)

  // 先分给最早达到上限的列，余量和取整误差交给后面的列。
  weighted.sort((a, b) => a.room / a.weight - b.room / b.weight)
  let totalWeight = weighted.reduce((sum, item) => sum + item.weight, 0)
  for (const { column, room, weight } of weighted) {
    const share = Math.min(room, Math.round(Math.abs(remaining) * weight / totalWeight))
    const change = shrinking ? -share : share
    widths[column.id] += change
    remaining -= change
    totalWeight -= weight
  }
  if (remaining > 0) {
    // 可伸展列已被手动固定或达到上限时，把剩余宽度交给最后一个仍可调整的列，
    // 避免表格比容器窄、最后一列与卡片右边框之间出现空白。
    const fallback = [...columns].reverse().find(column =>
      column.resize && overrides[column.id] === undefined)
    if (fallback) {
      const extra = Math.min(remaining, fallback.resize!.max - widths[fallback.id])
      widths[fallback.id] += extra
      remaining -= extra
    }
    if (remaining > 0 && columns.length > 0) {
      widths[columns[columns.length - 1].id] += remaining
    }
  }
  return widths
}

export function clearColumnWidthOverrides(
  overrides: TableColumnWidthOverrides,
  columnId?: string,
): TableColumnWidthOverrides {
  if (columnId === undefined) return {}

  const remaining = { ...overrides }
  delete remaining[columnId]
  return remaining
}
