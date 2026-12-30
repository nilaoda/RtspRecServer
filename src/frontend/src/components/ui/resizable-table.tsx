import * as React from 'react'
import { Columns3, RotateCcw } from 'lucide-react'

import { cn } from '@/lib/utils'
import { Button } from '@/components/ui/button'
import {
  DropdownMenu,
  DropdownMenuCheckboxItem,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { Popover, PopoverAnchor, PopoverContent } from '@/components/ui/popover'
import { Table, TableCell, TableHead } from '@/components/ui/table'
import { clampColumnWidth, type TableColumnWidth } from '@/components/ui/table-column-widths'
import type { TableLayout } from '@/components/ui/use-table-layout'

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
  pendingContainerWidth?: number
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

function TableLayoutMenu({ layout }: { layout: TableLayout }) {
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button type="button" variant="outline" size="sm" className="hidden h-9 px-3 text-[13px] lg:inline-flex">
          <Columns3 className="h-4 w-4" />
          列设置
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" className="w-48">
        <DropdownMenuLabel>显示列</DropdownMenuLabel>
        {layout.columns.map(column => column.label && (
          <DropdownMenuCheckboxItem
            key={column.id}
            checked={layout.visibleColumns.includes(column)}
            disabled={!column.hideable}
            onSelect={event => event.preventDefault()}
            onCheckedChange={checked => layout.setColumnVisible(column, checked)}
          >
            {column.label}
            {layout.autoHidden.has(column.id) && (
              <span className="ml-auto text-xs text-muted-foreground">自动折叠</span>
            )}
            {layout.shown.includes(column.id) && (
              <span className="ml-auto text-xs text-muted-foreground">手动显示</span>
            )}
          </DropdownMenuCheckboxItem>
        ))}
        <DropdownMenuSeparator />
        <DropdownMenuCheckboxItem
          checked={layout.compact}
          onSelect={event => event.preventDefault()}
          onCheckedChange={layout.setCompact}
        >
          紧凑模式
        </DropdownMenuCheckboxItem>
        <DropdownMenuSeparator />
        <DropdownMenuItem onSelect={layout.resetLayout}>
          <RotateCcw />
          恢复此表默认布局
        </DropdownMenuItem>
      </DropdownMenuContent>
    </DropdownMenu>
  )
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
  layout: TableLayout
}

const ResizableTable = React.forwardRef<HTMLTableElement, ResizableTableProps>(
  ({ layout, children, className, style, ...props }, ref) => {
    const { visibleColumns: columns, widths, overrides, setAvailableWidth } = layout
    const tableRef = React.useRef<HTMLTableElement>(null)
    const dragRef = React.useRef<ColumnDrag | null>(null)
    const committedColumnRef = React.useRef<string | null>(null)
    const focusOnCloseRef = React.useRef<HTMLElement | null>(null)
    const [resetMenu, setResetMenu] = React.useState<ResetMenu | null>(null)

    React.useImperativeHandle(ref, () => tableRef.current!, [])

    React.useLayoutEffect(() => {
      const container = tableRef.current?.parentElement
      if (!container || typeof ResizeObserver === 'undefined') return

      const observer = new ResizeObserver(([entry]) => {
        // 拖动中只预览列宽，避免滚动条变化导致拖动手柄所在的列被折叠。
        const width = Math.floor(entry.contentRect.width)
        if (dragRef.current) dragRef.current.pendingContainerWidth = width
        else setAvailableWidth(width)
      })
      observer.observe(container)
      return () => observer.disconnect()
    }, [setAvailableWidth])

    const totalWidth = columns.reduce((total, column) => total + widths[column.id], 0)

    // 松手时保留最后一帧，等正式宽度提交到 DOM 再移除预览样式。
    React.useLayoutEffect(() => {
      const columnId = committedColumnRef.current
      if (columnId === null) return
      clearDragStyles(tableRef.current, columnId)
      committedColumnRef.current = null
    }, [overrides])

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
      if (drag.pendingContainerWidth !== undefined) setAvailableWidth(drag.pendingContainerWidth)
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
      layout.setColumnWidth(drag.column.id, width)
    }

    const adjustWidth = (column: TableColumnWidth, delta: number) => {
      if (dragRef.current) return
      const currentWidth = widths[column.id]
      const width = clampColumnWidth(column, currentWidth + delta)
      if (width !== currentWidth) layout.setColumnWidth(column.id, width)
    }

    const openResetMenu = (menu: ResetMenu) => {
      if (dragRef.current) return
      focusOnCloseRef.current = null
      setResetMenu(menu)
    }

    const resetWidths = (columnId?: string) => {
      layout.resetWidths(columnId)
      focusOnCloseRef.current = resetMenu?.opener ?? null
      setResetMenu(null)
    }

    return (
      <ColumnResizeContext.Provider value={{ columns, widths, startResize, moveResize, finishResize, adjustWidth, openResetMenu }}>
        <Table
          {...props}
          ref={tableRef}
          className={cn('table-fixed', layout.compact && '[&_th]:h-8 [&_td]:py-0.5', className)}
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
}

function ResizableTableHead({ columnId, className, onContextMenu, ...props }: ResizableTableHeadProps) {
  const context = React.useContext(ColumnResizeContext)
  const gripRef = React.useRef<HTMLSpanElement>(null)
  const column = context?.columns.find((entry) => entry.id === columnId)
  if (!context || !column?.label) return null
  const label = column.label
  if (!column.resize) {
    return <TableHead {...props} className={className} onContextMenu={onContextMenu}>{label}</TableHead>
  }

  return (
    <TableHead
      {...props}
      className={cn('relative pr-4', className)}
      onContextMenu={(event) => {
        onContextMenu?.(event)
        if (event.defaultPrevented || !gripRef.current) return
        event.preventDefault()
        context.openResetMenu({ columnId, label, x: event.clientX, y: event.clientY, opener: gripRef.current })
      }}
    >
      {label}
      <span
        ref={gripRef}
        role="separator"
        aria-label={`调整${label}列宽`}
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
            context.openResetMenu({ columnId, label, x: rect.right, y: rect.bottom, opener })
          }
        }}
      >
        <span aria-hidden="true" className="h-4 w-px bg-current" />
      </span>
    </TableHead>
  )
}

function ResizableTableCell({ columnId, ...props }: React.ComponentPropsWithoutRef<typeof TableCell> & { columnId: string }) {
  const context = React.useContext(ColumnResizeContext)
  if (!context || context.widths[columnId] === undefined) return null
  return <TableCell {...props} />
}

export { ResizableTable, ResizableTableCell, ResizableTableHead, TableLayoutMenu }
