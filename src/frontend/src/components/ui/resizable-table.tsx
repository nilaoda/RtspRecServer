import * as React from 'react'

import { cn } from '@/lib/utils'
import { Button } from '@/components/ui/button'
import { Popover, PopoverAnchor, PopoverContent } from '@/components/ui/popover'
import { Table, TableHead } from '@/components/ui/table'
import {
  clampColumnWidth,
  clearColumnWidthOverrides,
  parseColumnWidthOverrides,
  resolveColumnWidths,
  type TableColumnWidth,
  type TableColumnWidthOverrides,
} from '@/components/ui/table-column-widths'

const dragTableWidth = '--rtsp-drag-table-width'
const dragColumnWidth = (columnId: string) => `--rtsp-drag-column-${columnId}`
const keyboardStep = 16

type ResizePointerEvent = React.PointerEvent<HTMLSpanElement>

type ColumnDrag = {
  column: TableColumnWidth
  pointerId: number
  startX: number
  startWidth: number
  tableWidth: number
}

type ResetMenu = {
  columnId: string
  label: string
  x: number
  y: number
  opener: HTMLElement
}

type ColumnResizeContextValue = {
  columns: readonly TableColumnWidth[]
  widths: Record<string, number>
  startResize: (column: TableColumnWidth, event: ResizePointerEvent) => void
  moveResize: (event: ResizePointerEvent) => void
  finishResize: (event: ResizePointerEvent, commit: boolean) => void
  adjustWidth: (column: TableColumnWidth, delta: number) => void
  openResetMenu: (menu: ResetMenu) => void
}

const ColumnResizeContext = React.createContext<ColumnResizeContextValue | null>(null)

function loadOverrides(storageKey: string, columns: readonly TableColumnWidth[]): TableColumnWidthOverrides {
  try {
    return parseColumnWidthOverrides(window.localStorage.getItem(storageKey), columns)
  } catch {
    return {}
  }
}

function clearDragStyles(table: HTMLTableElement | null, columnId: string) {
  table?.style.removeProperty(dragTableWidth)
  table?.style.removeProperty(dragColumnWidth(columnId))
}

function showDragWidth(table: HTMLTableElement | null, drag: ColumnDrag, width: number) {
  table?.style.setProperty(dragColumnWidth(drag.column.id), `${width}px`)
  table?.style.setProperty(dragTableWidth, `${drag.tableWidth + width - drag.startWidth}px`)
}

function widthAtPointer(drag: ColumnDrag, pointerX: number) {
  return clampColumnWidth(drag.column, drag.startWidth + pointerX - drag.startX)
}

type ResizableTableProps = React.ComponentPropsWithoutRef<typeof Table> & {
  tableId: string
  columns: readonly TableColumnWidth[]
}

const ResizableTable = React.forwardRef<HTMLTableElement, ResizableTableProps>(
  ({ tableId, columns, children, className, style, ...props }, ref) => {
    const storageKey = `rtsp_${tableId}_column_widths_v1`
    const tableRef = React.useRef<HTMLTableElement>(null)
    const dragRef = React.useRef<ColumnDrag | null>(null)
    const committedColumnRef = React.useRef<string | null>(null)
    const focusOnCloseRef = React.useRef<HTMLElement | null>(null)
    const [availableWidth, setAvailableWidth] = React.useState(0)
    const [overrides, setOverrides] = React.useState(() => loadOverrides(storageKey, columns))
    const overridesRef = React.useRef(overrides)
    const [resetMenu, setResetMenu] = React.useState<ResetMenu | null>(null)

    React.useImperativeHandle(ref, () => tableRef.current!, [])

    React.useLayoutEffect(() => {
      const container = tableRef.current?.parentElement
      if (!container || typeof ResizeObserver === 'undefined') return

      const observer = new ResizeObserver(([entry]) => setAvailableWidth(entry.contentRect.width))
      observer.observe(container)
      return () => observer.disconnect()
    }, [])

    const widths = React.useMemo(() => resolveColumnWidths(columns, availableWidth, overrides),
      [columns, availableWidth, overrides])
    const totalWidth = columns.reduce((total, column) => total + widths[column.id], 0)

    // 松手时保留最后一帧，等正式宽度提交到 DOM 再移除预览样式。
    React.useLayoutEffect(() => {
      const columnId = committedColumnRef.current
      if (columnId === null) return
      clearDragStyles(tableRef.current, columnId)
      committedColumnRef.current = null
    }, [overrides])

    const saveOverrides = (next: TableColumnWidthOverrides) => {
      overridesRef.current = next
      setOverrides(next)
      try {
        if (Object.keys(next).length === 0) {
          window.localStorage.removeItem(storageKey)
        } else {
          window.localStorage.setItem(storageKey, JSON.stringify(next))
        }
      } catch {
        // 禁用浏览器本地存储时仍保留当前页面的调整。
      }
    }

    const startResize = (column: TableColumnWidth, event: ResizePointerEvent) => {
      if (event.button !== 0 || event.ctrlKey || !event.isPrimary || dragRef.current) return
      event.preventDefault()
      event.stopPropagation()
      try {
        event.currentTarget.setPointerCapture(event.pointerId)
      } catch {
        return
      }
      dragRef.current = {
        column,
        pointerId: event.pointerId,
        startX: event.clientX,
        startWidth: widths[column.id],
        tableWidth: totalWidth,
      }
    }

    const moveResize = (event: ResizePointerEvent) => {
      const drag = dragRef.current
      if (drag?.pointerId !== event.pointerId) return
      showDragWidth(tableRef.current, drag, widthAtPointer(drag, event.clientX))
    }

    const finishResize = (event: ResizePointerEvent, commit: boolean) => {
      const drag = dragRef.current
      if (drag?.pointerId !== event.pointerId) return
      dragRef.current = null
      if (event.currentTarget.hasPointerCapture(event.pointerId)) {
        event.currentTarget.releasePointerCapture(event.pointerId)
      }

      const width = commit ? widthAtPointer(drag, event.clientX) : drag.startWidth
      if (width === drag.startWidth) {
        clearDragStyles(tableRef.current, drag.column.id)
        return
      }

      showDragWidth(tableRef.current, drag, width)
      committedColumnRef.current = drag.column.id
      saveOverrides({ ...overridesRef.current, [drag.column.id]: width })
    }

    const adjustWidth = (column: TableColumnWidth, delta: number) => {
      if (dragRef.current) return
      const currentWidth = overridesRef.current[column.id] ?? widths[column.id]
      const width = clampColumnWidth(column, currentWidth + delta)
      if (width !== currentWidth) saveOverrides({ ...overridesRef.current, [column.id]: width })
    }

    const openResetMenu = (menu: ResetMenu) => {
      if (dragRef.current) return
      focusOnCloseRef.current = null
      setResetMenu(menu)
    }

    const resetWidths = (columnId?: string) => {
      saveOverrides(clearColumnWidthOverrides(overridesRef.current, columnId))
      focusOnCloseRef.current = resetMenu?.opener ?? null
      setResetMenu(null)
    }

    return (
      <ColumnResizeContext.Provider value={{ columns, widths, startResize, moveResize, finishResize, adjustWidth, openResetMenu }}>
        <Table
          {...props}
          ref={tableRef}
          className={cn('table-fixed', className)}
          style={{ ...style, width: `var(${dragTableWidth}, ${totalWidth}px)` }}
        >
          <colgroup>
            {columns.map((column) => (
              <col key={column.id} style={{ width: `var(${dragColumnWidth(column.id)}, ${widths[column.id]}px)` }} />
            ))}
          </colgroup>
          {children}
        </Table>
        <Popover open={resetMenu !== null} onOpenChange={(open) => { if (!open) setResetMenu(null) }}>
          {resetMenu && (
            <>
              <PopoverAnchor asChild>
                <span
                  aria-hidden="true"
                  className="pointer-events-none fixed size-px"
                  style={{ left: resetMenu.x, top: resetMenu.y }}
                />
              </PopoverAnchor>
              <PopoverContent
                aria-label={`${resetMenu.label}列宽设置`}
                align="start"
                sideOffset={2}
                className="flex w-auto min-w-40 flex-col gap-0.5 p-1"
                onEscapeKeyDown={() => { focusOnCloseRef.current = resetMenu.opener }}
                onCloseAutoFocus={(event) => {
                  event.preventDefault()
                  focusOnCloseRef.current?.focus({ preventScroll: true })
                  focusOnCloseRef.current = null
                }}
              >
                <Button
                  type="button"
                  size="sm"
                  variant="ghost"
                  className="justify-start"
                  disabled={overrides[resetMenu.columnId] === undefined}
                  onClick={() => resetWidths(resetMenu.columnId)}
                >
                  恢复此列默认宽度
                </Button>
                <Button
                  type="button"
                  size="sm"
                  variant="ghost"
                  className="justify-start"
                  disabled={Object.keys(overrides).length === 0}
                  onClick={() => resetWidths()}
                >
                  恢复本表默认列宽
                </Button>
              </PopoverContent>
            </>
          )}
        </Popover>
      </ColumnResizeContext.Provider>
    )
  },
)
ResizableTable.displayName = 'ResizableTable'

type ResizableTableHeadProps = Omit<React.ComponentPropsWithoutRef<typeof TableHead>, 'children'> & {
  columnId: string
  children: string
}

function ResizableTableHead({ columnId, children, className, onContextMenu, ...props }: ResizableTableHeadProps) {
  const context = React.useContext(ColumnResizeContext)
  const gripRef = React.useRef<HTMLSpanElement>(null)
  const column = context?.columns.find((entry) => entry.id === columnId)
  if (!context || !column?.resize) {
    return <TableHead {...props} className={className} onContextMenu={onContextMenu}>{children}</TableHead>
  }

  return (
    <TableHead
      {...props}
      className={cn('relative pr-4', className)}
      onContextMenu={(event) => {
        onContextMenu?.(event)
        if (event.defaultPrevented || !gripRef.current) return
        event.preventDefault()
        context.openResetMenu({ columnId, label: children, x: event.clientX, y: event.clientY, opener: gripRef.current })
      }}
    >
      {children}
      <span
        ref={gripRef}
        role="separator"
        aria-label={`调整${children}列宽`}
        aria-orientation="vertical"
        aria-valuemin={column.resize.min}
        aria-valuemax={column.resize.max}
        aria-valuenow={context.widths[columnId]}
        tabIndex={0}
        title="拖动调整列宽，右键恢复默认"
        className="absolute inset-y-0 right-0 z-10 flex w-3 cursor-col-resize touch-none select-none items-center justify-center text-border hover:text-muted-foreground focus-visible:text-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-ring"
        onPointerDown={(event) => context.startResize(column, event)}
        onPointerMove={context.moveResize}
        onPointerUp={(event) => context.finishResize(event, true)}
        onPointerCancel={(event) => context.finishResize(event, false)}
        onLostPointerCapture={(event) => context.finishResize(event, false)}
        onClick={(event) => event.stopPropagation()}
        onKeyDown={(event) => {
          if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
            event.preventDefault()
            context.adjustWidth(column, event.key === 'ArrowLeft' ? -keyboardStep : keyboardStep)
          } else if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) {
            event.preventDefault()
            const opener = event.currentTarget
            const rect = opener.getBoundingClientRect()
            context.openResetMenu({ columnId, label: children, x: rect.right, y: rect.bottom, opener })
          }
        }}
      >
        <span aria-hidden="true" className="h-4 w-px bg-current" />
      </span>
    </TableHead>
  )
}

export { ResizableTable, ResizableTableHead }
