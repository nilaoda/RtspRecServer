import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { ChevronDown, ChevronLeft, ClipboardList, Copy, EllipsisVertical, FolderTree, Info, Loader2, Lock, LockOpen, RefreshCw, Search, Trash2 } from 'lucide-react'
import { toast } from 'sonner'

import { useAppContext } from '../../app/context'
import { setRecordingProtection } from '../../services/api'
import type { RecordingFileInfo } from '../../types'
import { filterRecordings, initialFilters, type RecordingFilters, type RecordingOrder } from './recording-filters'
import { recordingRows, type RecordingGroup } from './recording-groups'
import { useCoarseNow } from '../shared/now-context'
import { formatBytes, formatDateTime, formatDuration } from '../shared/format'
import PageHeader from '../shared/PageHeader'
import PlayLinkMenu from '../shared/play-link-menu'

import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import {
  Card,
  CardContent,
  CardHeader,
} from "@/components/ui/card"
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from "@/components/ui/alert-dialog"
import {
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
import { ResizableTable, ResizableTableCell, ResizableTableHead, TableLayoutMenu } from '@/components/ui/resizable-table'
import { useTableLayout } from '@/components/ui/use-table-layout'
import {
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/components/ui/table"
import type { TableColumnWidth } from '@/components/ui/table-column-widths'
import { cn } from "@/lib/utils"

type RecordingView = {
  filters: RecordingFilters
  order: RecordingOrder
  grouped: boolean
  expanded: number[]
}

const defaultView: RecordingView = { filters: initialFilters, order: 'newest', grouped: false, expanded: [] }

type DeleteTarget = { records: RecordingFileInfo[]; totalBytes: number }

const recordingColumns: readonly TableColumnWidth[] = [
  { id: 'selection', width: 38 },
  { id: 'fileName', label: '文件名', width: 230, autoMin: 176, grow: true, resize: { min: 120, max: 720 } },
  { id: 'fileSize', label: '大小', hideable: true, collapsePriority: 2, width: 120, resize: { min: 96, max: 240 } },
  { id: 'duration', label: '时长', hideable: true, collapsePriority: 2, width: 110, resize: { min: 88, max: 200 } },
  { id: 'recordedAt', label: '录制时间', hideable: true, width: 180, resize: { min: 160, max: 320 } },
  { id: 'filePath', label: '路径', hideable: true, collapsePriority: 1, width: 230, grow: true, resize: { min: 128, max: 1024 } },
  { id: 'actions', width: 110 },
]

const getRecordingPlayPath = (fileName: string) => `/api/recordings/play/${encodeURIComponent(fileName)}`

const formatRecordedDuration = (seconds?: number | null) => seconds != null && seconds > 0
  ? formatDuration(seconds * 1000)
  : '—'

const recordingPathKey = (path: string) => /^[a-z]:[/\\]|^\\\\/i.test(path)
  ? path.replaceAll('\\', '/').toLowerCase()
  : path

const RecordingTaskLink = ({ taskId }: { taskId?: number }) => taskId === undefined ? null : (
  <Button asChild variant="ghost" size="sm" className="h-8 text-muted-foreground hover:bg-muted hover:text-foreground lg:h-7 lg:w-7 lg:px-0">
    <Link to={`/tasks?task=${taskId}`} state={{ fromRecordings: true }} title="查看任务" aria-label={`查看任务 #${taskId}`}>
      <ClipboardList className="h-[15px] w-[15px]" />
      <span className="lg:hidden">查看任务</span>
    </Link>
  </Button>
)

const RecordingsPage = () => {
  const layout = useTableLayout('recordings', recordingColumns)
  const { recordings, recordingsStatus, reloadRecordings, getRecordingMediaInfo, tasks, deleteRecordings } = useAppContext()
  const [infoModal, setInfoModal] = useState<{ title: string; content: string } | null>(null)
  const [infoLoading, setInfoLoading] = useState(false)
  const [selectedPaths, setSelectedPaths] = useState<Set<string>>(() => new Set())
  const location = useLocation()
  const navigate = useNavigate()
  const [searchParams] = useSearchParams()
  const taskId = searchParams.get('taskId')
  // 视图跟随浏览器历史条目，不保存文件选择、确认弹窗和路径。
  const view: RecordingView = location.state?.recordingView ?? defaultView
  const { filters, order, grouped, expanded } = view
  const [searchDraft, setSearchDraft] = useState(filters.query)
  const composingSearch = useRef(false)
  const updateView = (changes: Partial<RecordingView>, clearTarget = false) => {
    navigate({ search: clearTarget ? '' : location.search }, {
      replace: true, state: { ...location.state, recordingView: { ...view, ...changes } },
    })
  }
  const now = useCoarseNow(60_000)
  const [changingProtection, setChangingProtection] = useState(false)
  const [deleteTarget, setDeleteTarget] = useState<DeleteTarget | null>(null)
  const [deleting, setDeleting] = useState(false)

  useEffect(() => {
    void reloadRecordings()
  }, [reloadRecordings])

  const onViewInfo = useCallback(
    async (filePath: string, fileName: string) => {
      setInfoLoading(true)
      setInfoModal({ title: fileName, content: '' })
      try {
        const info = await getRecordingMediaInfo(filePath)
        setInfoModal({ title: fileName, content: info })
      } catch {
        setInfoModal(null)
      } finally {
        setInfoLoading(false)
      }
    },
    [getRecordingMediaInfo],
  )

  const availableRecordings = useMemo(() => {
    const activePaths = new Set<string>()
    for (const task of tasks) {
      if (task.filePath && (task.status === 'Recording' || task.status === 1)) {
        activePaths.add(recordingPathKey(task.filePath))
      }
    }
    return recordings.filter((record) =>
      record.fileName.toLowerCase().endsWith('.ts') && !activePaths.has(recordingPathKey(record.filePath)))
  }, [recordings, tasks])

  const visibleRecordings = useMemo(
    () => filterRecordings(availableRecordings, filters, order, now),
    [availableRecordings, filters, order, now],
  )
  const rows = useMemo(() => grouped ? recordingRows(visibleRecordings, expanded) : visibleRecordings,
    [visibleRecordings, grouped, expanded])
  const isTarget = (record: RecordingFileInfo) => record.taskId != null && String(record.taskId) === taskId
  const target = taskId === null ? undefined : visibleRecordings.find(isTarget)
  const located = target !== undefined
  useEffect(() => {
    if (!located || recordingsStatus !== 'ready') return
    const target = Array.from(document.querySelectorAll<HTMLElement>('[data-located-recording]'))
      .find(element => element.getClientRects().length > 0)
    target?.scrollIntoView({ block: 'center' })
  }, [located, taskId, recordingsStatus, grouped])

  const totalBytes = useMemo(
    () => visibleRecordings.reduce((total, record) => total + record.fileSizeBytes, 0),
    [visibleRecordings],
  )
  const hasFilters = Boolean(filters.query.trim() || filters.start || filters.end || filters.dateMode !== 'single' ||
    filters.size !== 'all' || filters.unlinked)
  const invalidRange = filters.dateMode === 'range' && filters.start && filters.end && filters.start > filters.end
  const emptyMessage = hasFilters ? '没有符合条件的录像' : '暂无录制文件'
  const updateFilters = (changes: Partial<RecordingFilters>) => {
    updateView({ filters: { ...filters, ...changes } }, true)
    setSelectedPaths(new Set())
  }
  useEffect(() => {
    if (!composingSearch.current) setSearchDraft(filters.query)
  }, [filters.query])

  // 组头和折叠文件不参与全选、容量估算及删除确认，折叠时也清除已有选择。
  const selectable = useMemo(() => rows.filter((row): row is RecordingFileInfo =>
    !('files' in row) && !row.isProtected), [rows])
  const selectedRecordings = useMemo(
    () => selectable.filter(record => selectedPaths.has(record.filePath)),
    [selectable, selectedPaths],
  )
  const allSelected = selectable.length > 0 && selectedRecordings.length === selectable.length
  const someSelected = selectedRecordings.length > 0 && !allSelected
  const totalSelectedBytes = selectedRecordings.reduce((total, record) => total + record.fileSizeBytes, 0)

  // 刷新后已消失、正在录制或被保护的文件不再保留选择。
  useEffect(() => {
    if (selectedRecordings.length !== selectedPaths.size) {
      setSelectedPaths(new Set(selectedRecordings.map(record => record.filePath)))
    }
  }, [selectedRecordings, selectedPaths.size])

  const toggleSelection = useCallback((filePath: string) => {
    setSelectedPaths((previous) => {
      const next = new Set(previous)
      if (next.has(filePath)) {
        next.delete(filePath)
      } else {
        next.add(filePath)
      }
      return next
    })
  }, [])

  const toggleAll = () => {
    setSelectedPaths(new Set(allSelected ? [] : selectable.map(record => record.filePath)))
  }

  const changeProtection = async (record: RecordingFileInfo) => {
    setChangingProtection(true)
    try {
      await setRecordingProtection(record.fileName, !record.isProtected)
      toast.success(record.isProtected ? '已解除录像保护' : '已保护录像')
    } catch {
      // API 已提示错误，也刷新可能由其他客户端变更的状态。
    } finally {
      await reloadRecordings()
      setChangingProtection(false)
    }
  }

  const targetChanged = useMemo(() => {
    if (!deleteTarget) return false
    const current = new Map(selectable.map(record => [record.filePath, record]))
    return deleteTarget.records.some(record => {
      const latest = current.get(record.filePath)
      return !latest || latest.recordedAt !== record.recordedAt || latest.fileSizeBytes !== record.fileSizeBytes
    })
  }, [deleteTarget, selectable])

  const confirmDelete = useCallback(async () => {
    if (!deleteTarget || deleting || targetChanged) {
      return
    }

    setDeleting(true)
    try {
      const result = await deleteRecordings(deleteTarget.records.map(record => record.fileName))
      if (!result) {
        return
      }

      const failedNames = new Set(result.failedItems.map(item => item.fileName))
      const failedRecords = deleteTarget.records.filter(record => failedNames.has(record.fileName))
      setSelectedPaths(new Set(failedRecords.map(record => record.filePath)))
      setDeleteTarget(null)
    } finally {
      setDeleting(false)
    }
  }, [deleteTarget, deleteRecordings, deleting, targetChanged])

  const renderSelection = (record: RecordingFileInfo) => (
    <input
      type="checkbox"
      className="mt-1 h-4 w-4 shrink-0 accent-primary lg:mt-0"
      disabled={record.isProtected}
      checked={!record.isProtected && selectedPaths.has(record.filePath)}
      onChange={() => toggleSelection(record.filePath)}
      aria-label={`选择录像 ${record.fileName}`}
    />
  )

  const toggleGrouping = () => {
    const rootId = target?.retryRootTaskId ?? target?.taskId
    const open = !grouped && rootId != null && !expanded.includes(rootId) ? [...expanded, rootId] : expanded
    updateView({ grouped: !grouped, expanded: open })
    setSelectedPaths(new Set())
  }

  const renderGroup = (group: RecordingGroup) => {
    const { rootId, files, bytes, seconds, unknown, estimated } = group
    const toggle = () => {
      const next = group.expanded ? expanded.filter(id => id !== rootId) : [...expanded, rootId]
      updateView({ expanded: next }, group.expanded && files.some(isTarget))
    }
    return (
      <button type="button" aria-expanded={group.expanded} onClick={toggle}
        className="flex w-full min-w-0 items-center gap-2 rounded-lg border border-border bg-surface px-3 py-2.5 text-left text-sm transition-colors hover:bg-muted/60">
        <ChevronDown className={cn('size-4 shrink-0 transition-transform', !group.expanded && '-rotate-90')} />
        <span className="flex min-w-0 flex-1 flex-col gap-1 lg:flex-row lg:items-center lg:justify-between lg:gap-4">
          <span className="truncate font-medium" title={files[0].fileName}>重试组 #{rootId} · {files[0].fileName}</span>
          <span className="shrink-0 text-xs tabular-nums text-muted-foreground">
            {files.length} 个文件 · {formatBytes(bytes)} · {' '}
            {unknown === files.length ? '时长未知' : (
              <>{unknown ? '已知' : '累计'} {formatDuration(seconds * 1000)}{estimated && '（含估算）'}{unknown > 0 && ` · ${unknown} 个时长未知`}</>
            )}
          </span>
        </span>
      </button>
    )
  }

  const renderName = (record: RecordingFileInfo) => (
    <div className="flex items-center gap-1.5 text-sm font-medium">
      {grouped && record.taskId != null && (
        <span className="shrink-0 text-xs text-muted-foreground">
          #{record.taskId}{record.retryRootTaskId != null && ((record.autoRetryAttempt ?? 0) > 0 ? ` · 重试 ${record.autoRetryAttempt}` : ' · 手动重试')}
        </span>
      )}
      {record.isProtected && <span className="shrink-0 rounded bg-primary/10 px-1.5 py-0.5 text-xs text-primary">已保护</span>}
      <span className="truncate" title={record.fileName}>{record.fileName}</span>
    </div>
  )

  const copyText = async (text: string, label: string) => {
    try {
      await navigator.clipboard.writeText(text)
      toast.success(`已复制${label}`)
    } catch {
      toast.error('无法访问剪贴板，请使用 HTTPS 或允许浏览器剪贴板权限')
    }
  }

  const renderActions = (record: RecordingFileInfo, mobile = false) => {
    const hasRecording = record.fileSizeBytes > 0 && Boolean(record.filePath.trim())
    const actionButton = 'h-8 w-8 rounded-md text-muted-foreground hover:bg-muted hover:text-foreground lg:h-7 lg:w-7'
    return (
      <div className={cn('flex items-center justify-end gap-0.5', mobile && 'flex-wrap')}>
        {hasRecording && (
          <PlayLinkMenu
            path={getRecordingPlayPath(record.fileName)}
            name={record.fileName}
            withLabel={mobile}
            className={mobile ? 'h-8 px-2 text-muted-foreground hover:bg-muted hover:text-foreground' : actionButton}
            recordingInfo={{
              fileName: record.fileName,
              fileSizeBytes: record.fileSizeBytes,
              durationSeconds: record.recordedDurationSeconds,
            }}
          />
        )}
        <RecordingTaskLink taskId={record.taskId ?? undefined} />
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <Button variant="ghost" size="icon" className={actionButton} aria-label={`录像 ${record.fileName} 更多操作`} title="更多操作">
              <EllipsisVertical className="h-[15px] w-[15px]" />
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" className="max-w-[min(85vw,20rem)]">
            <DropdownMenuLabel className="break-words">{record.fileName}</DropdownMenuLabel>
            {hasRecording && (
              <DropdownMenuItem onSelect={() => void onViewInfo(record.filePath, record.fileName)}>
                <Info />查看媒体信息
              </DropdownMenuItem>
            )}
            <DropdownMenuItem onSelect={() => void copyText(record.fileName, '文件名')}><Copy />复制文件名</DropdownMenuItem>
            <DropdownMenuItem onSelect={() => void copyText(record.filePath, '完整路径')}><Copy />复制完整路径</DropdownMenuItem>
            <DropdownMenuItem disabled={changingProtection || deleting} onSelect={() => void changeProtection(record)}>
              {record.isProtected ? <LockOpen /> : <Lock />}
              {record.isProtected ? '解除保护' : '保护录像'}
            </DropdownMenuItem>
            <DropdownMenuSeparator />
            <DropdownMenuItem
              className="text-destructive focus:text-destructive"
              disabled={record.isProtected || deleting || changingProtection}
              onSelect={() => setDeleteTarget({ records: [record], totalBytes: record.fileSizeBytes })}
            >
              <Trash2 />删除录像
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    )
  }

  return (
    <div className="space-y-5 lg:flex lg:h-full lg:min-h-0 lg:flex-col">
      <PageHeader
        className="shrink-0"
        title="录像管理"
        description="管理已完成的录制文件，按日期、大小和关联任务筛选，并安全清理磁盘空间。"
        meta={(
          <span className="text-[13px] text-muted-foreground">
            显示 <span className="font-medium tabular-nums text-foreground">{visibleRecordings.length} / {availableRecordings.length}</span> 个文件 · 共 {formatBytes(totalBytes)}
          </span>
        )}
        actions={(
          <>
            {location.state?.fromTasks && (
              <Button variant="outline" onClick={() => navigate(-1)}><ChevronLeft className="h-4 w-4" />返回任务</Button>
            )}
            <Button variant={grouped ? 'secondary' : 'outline'} aria-pressed={grouped} onClick={toggleGrouping}>
              <FolderTree className="h-4 w-4" />按重试分组
            </Button>
            <Button onClick={reloadRecordings} variant="outline">
              <RefreshCw className="h-4 w-4" />
              刷新列表
            </Button>
          </>
        )}
      />

      <Card className="overflow-hidden lg:flex lg:min-h-0 lg:flex-1 lg:flex-col">
        <CardHeader className="shrink-0 gap-3 border-b border-border bg-surface px-4 py-3 sm:px-5">
          <div className="flex flex-wrap items-center gap-2">
            <div className="relative min-w-0 basis-full sm:min-w-[200px] sm:max-w-[260px] sm:flex-1 sm:basis-auto">
              <Search className="pointer-events-none absolute left-3 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
              <Input
                type="search" aria-label="搜索录像文件名" placeholder="搜索文件名"
                value={searchDraft}
                onChange={event => {
                  const value = event.target.value
                  setSearchDraft(value)
                  if (!composingSearch.current) updateFilters({ query: value })
                }}
                onCompositionStart={() => { composingSearch.current = true }}
                onCompositionEnd={event => {
                  composingSearch.current = false
                  const value = event.currentTarget.value
                  setSearchDraft(value)
                  updateFilters({ query: value })
                }}
                className="h-9 w-full pl-8"
              />
            </div>
            <Select
              value={filters.dateMode}
              onValueChange={value => updateFilters({
                dateMode: value as RecordingFilters['dateMode'], start: '', end: '',
              })}
            >
              <SelectTrigger aria-label="录制日期筛选" className="h-9 w-[112px] shrink-0">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="single">单日</SelectItem>
                <SelectItem value="range">日期范围</SelectItem>
                <SelectItem value="7">7 天以前</SelectItem>
                <SelectItem value="30">30 天以前</SelectItem>
              </SelectContent>
            </Select>
            {(filters.dateMode === 'single' || filters.dateMode === 'range') && (
              <Input type="date" className="h-9 w-40 min-w-0" value={filters.start}
                aria-label={filters.dateMode === 'single' ? '录制日期' : '开始日期'}
                onChange={event => updateFilters({ start: event.target.value })} />
            )}
            {filters.dateMode === 'range' && (
              <label className="flex items-center gap-2 text-[13px] text-muted-foreground">
                至
                <Input type="date" className="h-9 w-40 min-w-0" value={filters.end} aria-label="结束日期"
                  onChange={event => updateFilters({ end: event.target.value })} />
              </label>
            )}
            <Select
              value={filters.size}
              onValueChange={value => updateFilters({ size: value as RecordingFilters['size'] })}
            >
              <SelectTrigger aria-label="文件大小筛选" className="h-9 w-[200px] shrink-0">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="all">全部大小</SelectItem>
                <SelectItem value="zero">零字节</SelectItem>
                <SelectItem value="small">小文件（非空且小于 10 MB）</SelectItem>
              </SelectContent>
            </Select>
            <label className="flex items-center gap-2 text-[13px]">
              <input type="checkbox" className="h-4 w-4 accent-primary" checked={filters.unlinked}
                onChange={event => updateFilters({ unlinked: event.target.checked })} />
              未关联任务
            </label>
            <Select
              value={order}
              onValueChange={value => updateView({ order: value as RecordingOrder })}
            >
              <SelectTrigger aria-label="录像排序" className="h-9 w-[136px] shrink-0">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="newest">时间从新到旧</SelectItem>
                <SelectItem value="oldest">时间从旧到新</SelectItem>
                <SelectItem value="largest">大小从大到小</SelectItem>
                <SelectItem value="smallest">大小从小到大</SelectItem>
              </SelectContent>
            </Select>
            {hasFilters && (
              <Button variant="ghost" size="sm" onClick={() => updateFilters(initialFilters)}>清除筛选</Button>
            )}
            <div className="ml-auto">
              <TableLayoutMenu layout={layout} />
            </div>
          </div>
          {taskId !== null && (
            <div role="status" className="flex flex-wrap items-center gap-2 text-sm">
              <span className="break-all">
                {recordingsStatus === 'loading' ? '正在定位录像…' : recordingsStatus === 'error' ? '录像列表加载失败，请刷新重试' :
                  located ? `已定位任务 #${taskId} 的录像` : `未找到任务 #${taskId} 的录像，文件可能已删除或不再关联`}
              </span>
              <Button variant="ghost" size="sm" onClick={() => updateView({}, true)}>取消定位</Button>
            </div>
          )}
          {grouped && <p className="text-xs text-muted-foreground">按当前筛选结果统计。全选仅包含已展开和单独显示的未保护文件。</p>}
          {invalidRange && <p role="alert" className="text-sm text-destructive">开始日期不能晚于结束日期</p>}
        </CardHeader>
        <CardContent className="p-0 lg:flex lg:min-h-0 lg:flex-1 lg:flex-col">
          <div className="flex min-h-10 shrink-0 flex-wrap items-center justify-between gap-2 border-b border-border bg-background px-4 py-1.5 sm:px-5">
            <span className="text-xs text-muted-foreground">
              {selectedRecordings.length > 0
                ? <>已选 <span className="font-medium text-foreground">{selectedRecordings.length}</span> 项 · 预计释放 {formatBytes(totalSelectedBytes)}</>
                : '勾选未保护的录像后可批量删除'}
            </span>
            {selectedRecordings.length > 0 && (
              <div className="flex flex-wrap items-center gap-1.5">
                <Button
                  variant="destructive"
                  size="sm"
                  className="h-8"
                  disabled={deleting || changingProtection}
                  onClick={() =>
                    setDeleteTarget({
                      records: selectedRecordings,
                      totalBytes: totalSelectedBytes,
                    })
                  }
                >
                  <Trash2 className="h-3.5 w-3.5" />
                  删除选中
                </Button>
                <Button
                  variant="ghost"
                  size="sm"
                  className="h-8"
                  onClick={() => setSelectedPaths(new Set())}
                  disabled={deleting}
                >
                  取消选择
                </Button>
              </div>
            )}
          </div>
          <div className="hidden min-h-0 lg:block lg:flex-1">
            <ResizableTable layout={layout} containerClassName="max-h-[60vh] overscroll-contain lg:max-h-none lg:h-full">
              <TableHeader className="[&_th]:sticky [&_th]:top-0 [&_th]:z-10 [&_th]:border-b [&_th]:bg-surface">
                <TableRow className="bg-surface hover:bg-surface">
                  <TableHead>
                    <input
                      type="checkbox"
                      className="h-4 w-4 accent-primary"
                      checked={allSelected}
                      ref={(input) => {
                        if (input) input.indeterminate = someSelected
                      }}
                      onChange={toggleAll}
                      disabled={!selectable.length}
                      aria-label="全选未保护的录像文件"
                    />
                  </TableHead>
                  <ResizableTableHead columnId="fileName" />
                  <ResizableTableHead columnId="fileSize" />
                  <ResizableTableHead columnId="duration" />
                  <ResizableTableHead columnId="recordedAt" />
                  <ResizableTableHead columnId="filePath" />
                  <TableHead className="right-0 !z-20 bg-surface text-right shadow-[-1px_0_hsl(var(--border))]">操作</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {visibleRecordings.length === 0 ? (
                  <TableRow>
                    <TableCell colSpan={layout.visibleColumns.length} className="h-24 text-center">
                      {emptyMessage}
                    </TableCell>
                  </TableRow>
                ) : (
                  rows.map(record => 'files' in record ? (
                    <TableRow key={`group-${record.rootId}`}>
                      <TableCell colSpan={layout.visibleColumns.length} className="p-1">{renderGroup(record)}</TableCell>
                    </TableRow>
                  ) : (
                    <TableRow key={record.filePath} data-located-recording={isTarget(record) || undefined}
                      data-state={!record.isProtected && selectedPaths.has(record.filePath) ? 'selected' : undefined}
                      className={cn('group/row', isTarget(record) && 'bg-secondary/50 ring-2 ring-inset ring-primary')}>
                      <TableCell>{renderSelection(record)}</TableCell>
                      <TableCell>{renderName(record)}</TableCell>
                      <ResizableTableCell columnId="fileSize" className="text-[13px] tabular-nums text-muted-foreground">
                        {formatBytes(record.fileSizeBytes)}
                      </ResizableTableCell>
                      <ResizableTableCell columnId="duration" className="text-[13px] tabular-nums text-muted-foreground">
                        {formatRecordedDuration(record.recordedDurationSeconds)}
                      </ResizableTableCell>
                      <ResizableTableCell columnId="recordedAt" className="text-[13px] tabular-nums">
                        {formatDateTime(new Date(record.recordedAt))}
                      </ResizableTableCell>
                      <ResizableTableCell columnId="filePath" className="truncate text-xs text-muted-foreground" title={record.filePath}>
                        {record.filePath}
                      </ResizableTableCell>
                      <TableCell className={cn(
                        'sticky right-0 z-10 px-2 text-right shadow-[-1px_0_hsl(var(--border))]',
                        (!record.isProtected && selectedPaths.has(record.filePath)) || isTarget(record)
                          ? 'bg-secondary'
                          : 'bg-card group-hover/row:bg-muted',
                      )}>
                        {renderActions(record)}
                      </TableCell>
                    </TableRow>
                  ))
                )}
              </TableBody>
            </ResizableTable>
          </div>

          <div className="lg:hidden">
            {visibleRecordings.length > 0 && (
              <label className="flex items-center gap-2 px-3 pt-3 text-xs text-muted-foreground">
                <input
                  type="checkbox"
                  className="h-4 w-4 accent-primary"
                  checked={allSelected}
                  ref={(input) => {
                    if (input) input.indeterminate = someSelected
                  }}
                  onChange={toggleAll}
                  disabled={!selectable.length}
                  aria-label="全选未保护的录像文件"
                />
                全选未保护的录像
              </label>
            )}
            <div className="divide-y divide-border/70">
              {visibleRecordings.length === 0 ? (
                <div className="py-10 text-center text-[13px] text-muted-foreground">{emptyMessage}</div>
              ) : (
                rows.map(record => 'files' in record ? (
                  <div key={`group-${record.rootId}`} className="p-3">{renderGroup(record)}</div>
                ) : (
                  <div
                    key={record.filePath}
                    data-located-recording={isTarget(record) || undefined}
                    className={cn(
                      'space-y-2 p-3.5 transition-colors',
                      isTarget(record) && 'bg-secondary/50 ring-2 ring-inset ring-primary',
                      !record.isProtected && selectedPaths.has(record.filePath) && 'bg-secondary/35',
                    )}
                  >
                    <div className="flex items-start gap-2.5">
                      {renderSelection(record)}
                      <div className="min-w-0 flex-1">
                        {renderName(record)}
                        <div className="mt-1 text-xs tabular-nums text-muted-foreground">
                          {formatBytes(record.fileSizeBytes)} · {formatRecordedDuration(record.recordedDurationSeconds)} · {formatDateTime(new Date(record.recordedAt))}
                        </div>
                      </div>
                    </div>
                    {renderActions(record, true)}
                  </div>
                ))
              )}
            </div>
          </div>
        </CardContent>
      </Card>

      <AlertDialog
        open={deleteTarget != null}
        onOpenChange={(open) => {
          if (!open && !deleting) {
            setDeleteTarget(null)
          }
        }}
      >
        <AlertDialogContent className="flex max-h-[calc(100dvh-2rem)] max-w-[calc(100vw-2rem)] flex-col p-4 sm:max-w-[440px] sm:p-6">
          <AlertDialogHeader className="min-h-0 overflow-y-auto overscroll-contain">
            <AlertDialogTitle>确认删除录像文件？</AlertDialogTitle>
            <AlertDialogDescription asChild>
              <div className="space-y-2">
                <p>
                  将永久删除 {deleteTarget?.records.length ?? 0} 个文件（共 {formatBytes(deleteTarget?.totalBytes ?? 0)}），
                  此操作不可恢复，同名录制日志会一并删除。
                </p>
                {targetChanged && <p role="alert" className="text-destructive">录像状态已变化，请取消并重新选择。</p>}
                <ul className="max-h-32 space-y-1 overflow-y-auto rounded-md border bg-muted/30 p-2 text-left font-mono text-[11px] [overflow-wrap:anywhere]">
                  {deleteTarget?.records.slice(0, 8).map(({ fileName: name }) => (
                    <li key={name}>
                      {name}
                    </li>
                  ))}
                  {deleteTarget && deleteTarget.records.length > 8 && (
                    <li className="text-muted-foreground">…等 {deleteTarget.records.length} 个</li>
                  )}
                </ul>
              </div>
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter className="shrink-0">
            <AlertDialogCancel disabled={deleting}>取消</AlertDialogCancel>
            <AlertDialogAction
              className="bg-destructive hover:bg-destructive/90"
              disabled={deleting || targetChanged}
              onClick={(event) => {
                event.preventDefault()
                void confirmDelete()
              }}
            >
              {deleting ? '删除中…' : '确认删除'}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <Dialog open={Boolean(infoModal)} onOpenChange={(open) => !open && setInfoModal(null)}>
        <DialogContent className="max-w-3xl max-h-[80vh] flex flex-col">
          <DialogHeader>
            <DialogTitle>{infoModal?.title}</DialogTitle>
          </DialogHeader>
          <div className="flex-1 overflow-auto overflow-x-auto bg-muted/50 p-4 rounded-md font-mono text-xs">
            {infoLoading ? (
              <div className="flex items-center justify-center h-40">
                <Loader2 className="h-8 w-8 animate-spin text-muted-foreground" />
              </div>
            ) : (
              <pre className="whitespace-pre">{infoModal?.content}</pre>
            )}
          </div>
        </DialogContent>
      </Dialog>
    </div>
  )
}

export default RecordingsPage