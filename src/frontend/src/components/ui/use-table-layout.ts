import { useMemo, useRef, useState } from 'react'

import {
  clearColumnWidthOverrides,
  parseColumnWidthOverrides,
  parseTablePreferences,
  resolveTableLayout,
  type TableColumnWidth,
  type TableColumnWidthOverrides,
  type TablePreferences,
} from './table-column-widths'

function readPreference(key: string) {
  try {
    return window.localStorage.getItem(key)
  } catch {
    return null
  }
}

function savePreference(key: string, value: object | null) {
  try {
    if (value === null) window.localStorage.removeItem(key)
    else window.localStorage.setItem(key, JSON.stringify(value))
  } catch {
    // 禁用浏览器本地存储时仍保留当前页面的调整。
  }
}

export function useTableLayout(
  tableId: string,
  columns: readonly TableColumnWidth[],
  horizontalScroll = false,
) {
  const layoutKey = `rtsp_${tableId}_table_layout_v1`
  const widthKey = `rtsp_${tableId}_column_widths_v1`
  const [preferences, setPreferences] = useState(() => parseTablePreferences(readPreference(layoutKey), columns))
  // 始终按全部列读取宽度，隐藏列只退出布局计算，不丢失已保存的宽度。
  const [overrides, setOverrides] = useState(() => parseColumnWidthOverrides(readPreference(widthKey), columns))
  const overridesRef = useRef(overrides)
  const [availableWidth, setAvailableWidth] = useState(0)
  // 表头、空行、虚拟占位行和列设置都使用同一份实际布局。
  const resolved = useMemo(
    () => resolveTableLayout(columns, availableWidth, preferences, overrides, horizontalScroll),
    [columns, availableWidth, preferences, overrides, horizontalScroll],
  )

  const savePreferences = (next: TablePreferences) => {
    setPreferences(next)
    savePreference(layoutKey, next.compact || next.hidden.length || next.shown.length ? next : null)
  }

  const saveOverrides = (next: TableColumnWidthOverrides) => {
    overridesRef.current = next
    setOverrides(next)
    savePreference(widthKey, Object.keys(next).length ? next : null)
  }

  return {
    columns,
    ...resolved,
    setAvailableWidth,
    compact: preferences.compact,
    shown: preferences.shown,
    overrides,
    setColumnVisible(column: TableColumnWidth, visible: boolean) {
      if (!column.hideable) return
      const hidden = preferences.hidden.filter(id => id !== column.id)
      const shown = preferences.shown.filter(id => id !== column.id)
      if (visible) shown.push(column.id)
      else hidden.push(column.id)
      savePreferences({ ...preferences, hidden, shown })
    },
    setCompact(compact: boolean) {
      savePreferences({ ...preferences, compact })
    },
    setColumnWidth(columnId: string, width: number) {
      saveOverrides({ ...overridesRef.current, [columnId]: width })
    },
    resetWidths(columnId?: string) {
      saveOverrides(clearColumnWidthOverrides(overridesRef.current, columnId))
    },
    resetLayout() {
      savePreferences({ hidden: [], shown: [], compact: false })
      saveOverrides({})
    },
  }
}

export type TableLayout = ReturnType<typeof useTableLayout>
