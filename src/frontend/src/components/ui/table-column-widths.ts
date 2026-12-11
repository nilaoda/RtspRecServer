export type TableColumnWidth = {
  id: string
  width: number
  grow?: boolean
  resize?: { min: number; max: number }
}

export type TableColumnWidthOverrides = Partial<Record<string, number>>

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

export function resolveColumnWidths(
  columns: readonly TableColumnWidth[],
  availableWidth: number,
  overrides: TableColumnWidthOverrides,
): Record<string, number> {
  const baseWidth = columns.reduce((total, column) => total + column.width, 0)
  const growBase = columns.reduce((total, column) =>
    column.grow && column.resize ? total + column.width : total, 0)
  const extra = Math.max(0, availableWidth - baseWidth)

  return Object.fromEntries(columns.map((column) => {
    if (!column.resize) return [column.id, column.width]

    // 按默认宽度分配余量，不让一列改宽时挤压相邻列。
    const growth = column.grow && growBase > 0 ? Math.floor(extra * column.width / growBase) : 0
    return [column.id, overrides[column.id] ?? clampColumnWidth(column, column.width + growth)]
  }))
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
