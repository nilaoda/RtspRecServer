import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { Loader2, Plus, EllipsisVertical, Copy, Info, Download, Trash2, StopCircle, Ban, RefreshCw, CalendarClock, ChevronLeft, ChevronRight, FileText, Pencil, Sparkles, GanttChart, List } from 'lucide-react'
import { toast } from 'sonner'

import { useAppContext } from '../../app/context'
import { useNow, useNowGetter } from '../shared/now-context'
import { extendLiveTasks, getTaskLog, retryTask } from '../../services/api'
import type { RecordingTaskDto, RecordingTaskRuntimeSnapshot } from '../../types'
import { formatBytes, formatDateTime } from '../shared/format'
import {
  activeRetriesByRoot, getRecordedDurationMs, isAutoRetry, normalizeStatus, pendingLabel, retryRootId,
  type RecordingStatusKey,
} from '../shared/recording-task'
import { CancelTaskDialog, TaskRetryInfo } from '../shared/TaskRetry'
import { useRecordingRuntime } from '../shared/useRecordingRuntime'
import { ConflictWarning } from '../shared/ConflictWarning'
import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
import TaskFormDialog from './TaskFormDialog'
import TaskTimeline from './TaskTimeline'
import {
  canEditTaskEndTime,
  canEditTaskTime,
  createTaskEditorSession,
  prepareTaskEdit,
  requiresFutureTaskEnd,
  saveTaskEditorSession,
  updateTaskEditorSession,
  type TaskEditorSession,
} from './task-edit-policy'
import { getTaskFormInitialValues, type TaskFormInitialValues } from './task-form-values'
import { historyQuery, matchesActiveTask, tabStatuses, taskFilters } from './task-filters'
import { useTaskPage } from './useTaskPage'
import TsCheckDialog from './TsCheckDialog'
import PlayLinkMenu from '../shared/play-link-menu'
import { tsCodecText, tsTrackText, tsVerdictClass, tsVerdictLabel } from './ts-display'

import { cn } from "@/lib/utils"
import { Button } from "@/components/ui/button"
import {
  Card,
  CardContent,
  CardHeader,
  CardTitle,
} from "@/components/ui/card"
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
import {
  Tooltip,
  TooltipContent,
  TooltipProvider,
  TooltipTrigger,
} from "@/components/ui/tooltip"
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
import { Badge } from "@/components/ui/badge"
import { Progress } from "@/components/ui/progress"
import { DateTimePicker } from "@/components/ui/date-time-picker"
import { Input } from "@/components/ui/input"
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuLabel, DropdownMenuTrigger } from '@/components/ui/dropdown-menu'
import {
  Tabs,
  TabsContent,
  TabsList,
  TabsTrigger,
} from "@/components/ui/tabs"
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

// 录制中即使还没有检测数据也可打开详情，弹窗会随 WebSocket 推送实时刷新
const canOpenTsCheck = (task: RecordingTaskDto, status: RecordingStatusKey) =>
  Boolean(task.tsCheck) || status === 'Recording'

const formatDuration = (milliseconds: number) => {
  if (!Number.isFinite(milliseconds) || milliseconds < 0) {
    return '--'
  }
  const totalSeconds = Math.floor(milliseconds / 1000)
  const hours = Math.floor(totalSeconds / 3600)
  const minutes = Math.floor((totalSeconds % 3600) / 60)
  const seconds = totalSeconds % 60
  const pad = (value: number) => String(value).padStart(2, '0')
  return `${pad(hours)}:${pad(minutes)}:${pad(seconds)}`
}

const statusLabel: Record<RecordingStatusKey, string> = {
  Pending: '等待中',
  Recording: '录制中',
  Completed: '已完成',
  Failed: '失败',
  Stopped: '已停止',
}

const statusVariant: Record<RecordingStatusKey, "default" | "secondary" | "destructive" | "outline"> = {
  Pending: 'secondary', // warning -> secondary (yellowish/gray)
  Recording: 'default', // processing -> primary (blue/black)
  Completed: 'outline', // success -> outline (greenish via class)
  Failed: 'destructive', // error -> destructive (red)
  Stopped: 'secondary', // default -> secondary
}

type TaskTab = 'active' | 'completed'

const PAGE_SIZE = 20

const taskColumns: readonly TableColumnWidth[] = [
  { id: 'selection', width: 36 },
  { id: 'id', label: 'ID', width: 52 },
  { id: 'status', label: '状态', width: 96 },
  { id: 'displayName', label: '任务名称', width: 124, autoMin: 108, grow: true, resize: { min: 88, max: 600 } },
  { id: 'channel', label: '频道', hideable: true, collapsePriority: 3, width: 136, grow: true, resize: { min: 96, max: 480 } },
  { id: 'time', label: '时间', hideable: true, width: 144, resize: { min: 136, max: 320 } },
  { id: 'duration', label: '时长 / 进度', hideable: true, width: 164, resize: { min: 156, max: 320 } },
  { id: 'size', label: '写入速率 / 大小', hideable: true, collapsePriority: 2, width: 128, resize: { min: 120, max: 300 } },
  { id: 'tsCheck', label: 'TS 检测', hideable: true, collapsePriority: 1, width: 156, grow: true, resize: { min: 128, max: 480 } },
  // 历史任务最多同时显示五个操作按钮。
  { id: 'actions', width: 196 },
]

const taskTabs: Record<TaskTab, { label: string; empty: string }> = {
  active: { label: '录制与计划', empty: '暂无正在录制或等待中的任务' },
  completed: { label: '历史任务', empty: '暂无历史任务' },
}

const getTaskTab = (status: RecordingStatusKey): TaskTab => {
  if (status === 'Pending' || status === 'Recording') {
    return 'active'
  }
  return 'completed'
}

const parseTaskTime = (value?: string) => {
  if (!value) {
    return Number.NaN
  }
  const time = new Date(value).getTime()
  return Number.isFinite(time) ? time : Number.NaN
}

type TaskDisplay = {
  normalizedStatus: RecordingStatusKey
  start: number
  displayStart: number
  startedAt: number
  plannedDuration: number
  recordedDuration: number | null
  progress: number
  bitrateDisplay: string
  showInfoActions: boolean
  canEditEndTime: boolean
  canEditTaskTime: boolean
  canFollowAutoRec: boolean
  canRetry: boolean
  activeRetry?: RecordingTaskDto
}

const getTaskDisplay = (task: RecordingTaskDto, nowMs: number, retries: Map<number, RecordingTaskDto>): TaskDisplay => {
  const normalizedStatus = normalizeStatus(task.status)
  const retryable = normalizedStatus === 'Failed' || normalizedStatus === 'Stopped'
  const activeRetry = retryable ? retries.get(retryRootId(task)) : undefined
  const start = parseTaskTime(task.startTime)
  const end = parseTaskTime(task.endTime)
  const startedAt = parseTaskTime(task.startedAt)
  const finishedAt = parseTaskTime(task.finishedAt)
  // 显示开始时间与计划时长必须使用同一个时间基准：
  // - 普通直播已实际开始：用 startedAt
  // - 待启动的普通直播：不早于当前时间、预约时间和重试允许时间
  // - 回看及其余任务：用预约开始时间
  let displayStart = start
  if (task.isLive && !task.isLookback) {
    if (Number.isFinite(startedAt)) displayStart = startedAt
    else if (normalizedStatus === 'Pending') {
      const notBefore = Date.parse(task.retryNotBefore ?? '')
      displayStart = Math.max(start, nowMs, Number.isFinite(notBefore) ? notBefore : nowMs)
    }
  }
  // 统一按秒截断，和 formatDateTime/formatDuration 的显示精度保持一致
  const toWholeSecond = (value: number) => Math.floor(value / 1000) * 1000
  const plannedDuration = Number.isFinite(displayStart) && Number.isFinite(end)
    ? Math.max(0, toWholeSecond(end) - toWholeSecond(displayStart))
    : 0
  const recordedDuration = getRecordedDurationMs(task, nowMs, startedAt, finishedAt)
  const progress = normalizedStatus === 'Pending'
    ? 0
    : normalizedStatus === 'Completed'
      ? 100
      : (plannedDuration > 0 && recordedDuration != null ? Math.min(100, Math.max(0, (recordedDuration / plannedDuration) * 100)) : 0)

  let bitrateDisplay = '--'
  if (task.currentBitrateKbps !== undefined && task.currentBitrateKbps > 0) {
    bitrateDisplay = `${task.currentBitrateKbps.toFixed(1)} kbps`
  } else if (Number.isFinite(startedAt) && task.bytesWritten > 0) {
    const endTime = Number.isFinite(finishedAt) ? finishedAt : nowMs
    const durationSeconds = Math.max(1, (endTime - startedAt) / 1000)
    const bitrateKbps = (task.bytesWritten * 8) / (durationSeconds * 1000)
    bitrateDisplay = `${bitrateKbps.toFixed(1)} kbps`
  }

  return {
    normalizedStatus,
    start,
    displayStart,
    startedAt,
    plannedDuration,
    recordedDuration,
    progress,
    bitrateDisplay,
    showInfoActions: ['Completed', 'Failed', 'Stopped'].includes(normalizedStatus),
    canEditEndTime: canEditTaskEndTime(normalizedStatus, task.isHls, task.isLive),
    canEditTaskTime: canEditTaskTime(normalizedStatus),
    canFollowAutoRec: task.autoRecRuleId != null && task.autoRecOverride === true && normalizedStatus === 'Pending',
    canRetry: retryable && !activeRetry,
    activeRetry,
  }
}

const getTaskDownloadFileName = (task: RecordingTaskDto) => {
  const pathName = task.filePath?.split(/[\\/]/).pop()
  if (pathName) {
    return pathName
  }

  const taskName = task.taskName.trim() || `task-${task.id}`
  return taskName.toLowerCase().endsWith('.ts') ? taskName : `${taskName}.ts`
}

const getTaskDownloadUrl = (task: RecordingTaskDto) =>
  `/api/tasks/${task.id}/download/${encodeURIComponent(getTaskDownloadFileName(task))}`

const getTaskPlayPath = (task: RecordingTaskDto) =>
  `/api/tasks/${task.id}/play/${encodeURIComponent(getTaskDownloadFileName(task))}`

const TaskStatusBadge = ({ status, skipped }: { status: RecordingStatusKey; skipped?: boolean }) => (
  <Badge variant={statusVariant[status]} className={cn(
    "whitespace-nowrap",
    status === 'Completed' && "bg-green-100 text-green-800 dark:bg-green-900/30 dark:text-green-400 border-green-200 dark:border-green-800",
    status === 'Failed' && "bg-red-100 text-red-800 dark:bg-red-900/30 dark:text-red-400 border-red-200 dark:border-red-800",
    status === 'Pending' && "bg-yellow-100 text-yellow-800 dark:bg-yellow-900/30 dark:text-yellow-400 border-yellow-200 dark:border-yellow-800",
    status === 'Recording' && "animate-pulse"
  )}>
    {skipped ? '已跳过' : statusLabel[status]}
  </Badge>
)

const TaskStatusDetail = ({ task, status, runtime, onViewFailure }: {
  task: RecordingTaskDto
  status: RecordingStatusKey
  runtime: RecordingTaskRuntimeSnapshot | null
  onViewFailure: (task: RecordingTaskDto) => void
}) => {
  const now = useNow()
  if (status === 'Failed' && task.errorMessage) {
    return (
      <Button variant="link" className="mt-1 h-auto px-0 py-0 text-xs" onClick={() => onViewFailure(task)}>
        失败详情
      </Button>
    )
  }

  const reason = runtime?.pendingReasons[task.id]
  const sharedCount = runtime?.sharedTaskCounts[task.id] ?? 0
  const detail = status === 'Pending' ? pendingLabel(task, reason, now.getTime())
    : status === 'Recording' && sharedCount > 1 ? `共享收流 · ${sharedCount} 个任务` : null
  return detail && <div className="mt-1 text-xs text-muted-foreground">{detail}</div>
}

const TaskProgress = ({
  recordedDuration,
  plannedDuration,
  progress,
  status,
}: {
  recordedDuration: number | null
  plannedDuration: number
  progress: number
  status: RecordingStatusKey
}) => (
  <div className="w-full space-y-1">
    <div className="flex justify-between gap-2 whitespace-nowrap font-mono text-xs">
      <span>{recordedDuration == null ? '--:--:--' : formatDuration(recordedDuration)}</span>
      <span className="text-muted-foreground">/ {formatDuration(plannedDuration)}</span>
    </div>
    <Progress value={progress} className="h-1.5" indicatorClassName={cn(
      status === 'Failed' ? 'bg-destructive' :
      status === 'Stopped' ? 'bg-yellow-500' :
      status === 'Completed' ? 'bg-green-500' :
      'bg-primary'
    )} />
  </div>
)

const TasksPage = () => {
  const layout = useTableLayout('tasks', taskColumns)
  const { tasks, historyTotal, taskRevision, channels, autoRecRules, reloadTasks, stopTask, stopTasks, updateTaskEndTime, updateTaskTime, followAutoRecTask, deleteTask, deleteTasks, getTaskMediaInfo, totalBitrateKbps } = useAppContext()
  const now = useNow()
  const getNow = useNowGetter()
  const [searchParams, setSearchParams] = useSearchParams()
  const linkedTaskId = searchParams.get('task')
  const linkedActive = linkedTaskId === null ? undefined : tasks.find((task) => String(task.id) === linkedTaskId)
  const [createOpen, setCreateOpen] = useState(false)
  const [copyTaskInitialValues, setCopyTaskInitialValues] = useState<TaskFormInitialValues | null>(null)
  const [rescheduleTask, setRescheduleTask] = useState<RecordingTaskDto | null>(null)
  const [retryTarget, setRetryTarget] = useState<RecordingTaskDto | null>(null)
  const [retrySubmitting, setRetrySubmitting] = useState(false)
  const retries = useMemo(() => activeRetriesByRoot(tasks), [tasks])
  const existingRetry = retryTarget && retries.get(retryRootId(retryTarget))
  const [tsDialogTaskId, setTsDialogTaskId] = useState<number | null>(null)
  const [infoModal, setInfoModal] = useState<{ title: string; content: string; wrap?: boolean } | null>(null)
  const [infoTaskId, setInfoTaskId] = useState<number | null>(null)
  const [infoLoading, setInfoLoading] = useState(false)
  const detailsRequest = useRef(0)
  const [logModal, setLogModal] = useState<{ title: string; content: string; truncated: boolean } | null>(null)
  const [logLoading, setLogLoading] = useState(false)
  const timeline = searchParams.get('view') === 'timeline' && searchParams.get('tab') !== 'completed'
  const showTimeline = timeline && linkedTaskId === null
  const range = timeline ? null : searchParams.get('range')
  const filterTime = range === 'next' ? now.getTime() : new Date(now).setHours(0, 0, 0, 0)
  const filters = useMemo(() => {
    const params = new URLSearchParams(searchParams)
    if (timeline) params.delete('range')
    return taskFilters(params, new Date(filterTime))
  }, [searchParams, filterTime, timeline])
  const requestedPage = Number(searchParams.get('page'))
  const page = Number.isInteger(requestedPage) && requestedPage > 0 ? Math.min(requestedPage, 2147483647) : 1
  const isHistory = linkedTaskId === null && filters.tab === 'completed'
  const query = useMemo(() => isHistory ? historyQuery(filters, page, PAGE_SIZE) : null, [isHistory, filters, page])
  const remote = useTaskPage(query, linkedActive ? null : linkedTaskId, taskRevision)
  const linkedTask = linkedTaskId !== null ? linkedActive ?? remote?.items[0] : undefined
  const activeTab = linkedTask ? getTaskTab(normalizeStatus(linkedTask.status)) : filters.tab
  const filterCount = [filters.status, filters.source, filters.range].filter(Boolean).length
  const hasFilters = filterCount > 0 || Boolean(filters.query)
  const [showFilters, setShowFilters] = useState(false)
  const loading = (isHistory || linkedTaskId !== null) && !linkedActive && !remote
  const emptyMessage = loading ? '正在加载任务…' : remote?.error ?? (
    hasFilters ? '没有符合筛选条件的任务' : taskTabs[activeTab].empty
  )
  const updateFilter = (key: string, value: string) => {
    const next = new URLSearchParams(searchParams)
    next.delete('page')
    if (key === 'range') {
      next.delete('start')
      next.delete('end')
    }
    if (value) next.set(key, value)
    else next.delete(key)
    setSearchParams(next, { replace: true })
  }
  const toggleView = () => {
    const next = new URLSearchParams(searchParams)
    next.delete('page')
    if (timeline) {
      next.delete('view')
      next.delete('date')
    } else {
      next.set('view', 'timeline')
      if (filters.start) next.set('date', filters.start)
      if (filters.range === 'yesterday' && filters.from != null) next.set('date', formatDateTime(new Date(filters.from)).slice(0, 10))
    }
    setSearchParams(next)
  }
  const setPage = (value: number) => updateFilter('page', String(value))
  const resetFilters = (tab: string) => setSearchParams(tab === 'completed' ? { tab } : {})
  const [selectedTaskIds, setSelectedTaskIds] = useState<Set<number>>(() => new Set())
  const [bulkStopConfirmOpen, setBulkStopConfirmOpen] = useState(false)
  const [bulkDeleteConfirmOpen, setBulkDeleteConfirmOpen] = useState(false)
  const [extending, setExtending] = useState(false)

  const taskCounts = { active: tasks.length, completed: historyTotal }
  const runtime = useRecordingRuntime(activeTab === 'active' && !loading && tasks.length > 0)
  const visibleTasks = useMemo(() => {
    if (linkedTaskId !== null) return linkedTask ? [linkedTask] : []
    if (isHistory) return remote?.items ?? []
    const filtered = tasks.filter(task => matchesActiveTask(task, normalizeStatus(task.status), filters))
    if (showTimeline) return filtered
    return filtered.sort((left, right) => {
      const leftStatus = normalizeStatus(left.status)
      const rightStatus = normalizeStatus(right.status)
      if (leftStatus !== rightStatus) return leftStatus === 'Recording' ? -1 : 1
      if (leftStatus === 'Recording') return right.id - left.id
      const leftStart = parseTaskTime(left.startTime)
      const rightStart = parseTaskTime(right.startTime)
      return (Number.isFinite(leftStart) ? leftStart : 0) - (Number.isFinite(rightStart) ? rightStart : 0) || right.id - left.id
    })
  }, [tasks, linkedTask, linkedTaskId, filters, isHistory, remote, showTimeline])

  const total = isHistory ? remote?.total ?? 0 : visibleTasks.length
  const totalPages = Math.max(1, Math.ceil(total / PAGE_SIZE))
  const currentPage = isHistory ? remote?.page ?? 1 : Math.min(page, totalPages)
  const pagedTasks = useMemo(
    () => isHistory ? visibleTasks : visibleTasks.slice((currentPage - 1) * PAGE_SIZE, currentPage * PAGE_SIZE),
    [visibleTasks, currentPage, isHistory],
  )
  const rangeStart = total === 0 ? 0 : (currentPage - 1) * PAGE_SIZE + 1
  const rangeEnd = Math.min(currentPage * PAGE_SIZE, total)
  const tsDialogTask = tsDialogTaskId == null ? null : visibleTasks.find(task => task.id === tsDialogTaskId) ?? null

  const selectedTasks = useMemo(
    () => visibleTasks.filter((task) => selectedTaskIds.has(task.id)),
    [visibleTasks, selectedTaskIds],
  )
  const selectedRecordingIds = useMemo(
    () => selectedTasks.filter((task) => normalizeStatus(task.status) === 'Recording').map((task) => task.id),
    [selectedTasks],
  )
  const selectedLiveRecordingIds = useMemo(
    () => selectedTasks.filter((task) => task.isLive && normalizeStatus(task.status) === 'Recording').map((task) => task.id),
    [selectedTasks],
  )
  const selectedDeletableIds = useMemo(
    // 历史任务均已结束，跨页只需保留 ID；批量删除时服务端会再次检查状态。
    () => isHistory ? Array.from(selectedTaskIds)
      : selectedTasks.filter((task) => normalizeStatus(task.status) !== 'Recording').map((task) => task.id),
    [isHistory, selectedTaskIds, selectedTasks],
  )
  const pageTaskIds = useMemo(() => pagedTasks.map((task) => task.id), [pagedTasks])
  const allPageSelected = pageTaskIds.length > 0 && pageTaskIds.every((id) => selectedTaskIds.has(id))
  const somePageSelected = pageTaskIds.some((id) => selectedTaskIds.has(id)) && !allPageSelected
  const selectedCount = isHistory ? selectedTaskIds.size : selectedTasks.length

  const toggleTaskSelection = useCallback((id: number) => {
    setSelectedTaskIds((previous) => {
      const next = new Set(previous)
      if (next.has(id)) {
        next.delete(id)
      } else {
        next.add(id)
      }
      return next
    })
  }, [])

  const togglePageSelection = useCallback(() => {
    setSelectedTaskIds((previous) => {
      const next = new Set(previous)
      if (allPageSelected) {
        pageTaskIds.forEach((id) => next.delete(id))
      } else {
        pageTaskIds.forEach((id) => next.add(id))
      }
      return next
    })
  }, [allPageSelected, pageTaskIds])

  const clearSelection = useCallback(() => {
    setSelectedTaskIds(new Set())
  }, [])

  useEffect(() => {
    clearSelection()
    setBulkStopConfirmOpen(false)
    setBulkDeleteConfirmOpen(false)
  }, [clearSelection, linkedTaskId, activeTab, showTimeline, filters.query, filters.status, filters.source, filters.range, filters.start, filters.end])

  useEffect(() => {
    if (isHistory) return
    setSelectedTaskIds((previous) => {
      if (!previous.size) return previous
      const existing = new Set(visibleTasks.map((task) => task.id))
      let changed = false
      const next = new Set<number>()
      for (const id of previous) {
        if (existing.has(id)) {
          next.add(id)
        } else {
          changed = true
        }
      }
      return changed ? next : previous
    })
  }, [visibleTasks, isHistory])

  const [deleteConfirmOpen, setDeleteConfirmOpen] = useState<{ isOpen: boolean; taskId: number | null }>({ isOpen: false, taskId: null })
  const [stopConfirmOpen, setStopConfirmOpen] = useState<{ isOpen: boolean; taskId: number | null }>({ isOpen: false, taskId: null })
  const [cancelTarget, setCancelTarget] = useState<RecordingTaskDto | null>(null)
  const [taskEditor, setTaskEditor] = useState<TaskEditorSession | null>(null)
  const timeEditor = taskEditor?.mode === 'time' ? taskEditor : null
  const endEditor = taskEditor?.mode === 'end' ? taskEditor : null
  const endEditTask = endEditor ? tasks.find((task) => task.id === endEditor.original.id) ?? endEditor.original : undefined
  const fixedRtspEnd = endEditTask && normalizeStatus(endEditTask.status) === 'Recording' &&
    endEditTask.canExtendRtspPlayback === false

  useEffect(() => {
    if (rescheduleTask && retries.has(retryRootId(rescheduleTask))) {
      setRescheduleTask(null)
      toast.info('已有同一录制的重试任务，已取消重新安排')
    }
  }, [rescheduleTask, retries])

  const openRetry = (task: RecordingTaskDto) => {
    if (task.isLive && !task.isLookback && parseTaskTime(task.endTime) <= now.getTime()) {
      setRetryTarget(null)
      setRescheduleTask(task)
    } else {
      setRetryTarget(task)
    }
  }

  const openTaskCopy = (task: RecordingTaskDto) => {
    setCopyTaskInitialValues(getTaskFormInitialValues(task))
  }

  const confirmRetry = async () => {
    if (!retryTarget || retrySubmitting || existingRetry) return
    if (retryTarget.isLive && !retryTarget.isLookback && parseTaskTime(retryTarget.endTime) <= now.getTime()) {
      openRetry(retryTarget)
      return
    }

    setRetrySubmitting(true)
    try {
      const task = await retryTask(retryTarget.id)
      const failed = normalizeStatus(task.status) === 'Failed'
      if (failed) {
        const error = task.errorMessage?.trim()
        toast.error(`重试任务 #${task.id} 已创建但已失败，请查看历史任务${error ? `：${error}` : ''}`)
      } else {
        toast.success('已创建重试任务')
      }
      setRetryTarget(null)
      clearSelection()
      setSearchParams({ task: String(task.id) })
      void reloadTasks()
    } catch {
      // 另一客户端可能已创建同链重试，请求层会提示失败原因。
      void reloadTasks()
    } finally {
      setRetrySubmitting(false)
    }
  }

  const closeDetails = useCallback(() => {
    detailsRequest.current += 1
    setInfoModal(null)
    setInfoTaskId(null)
    setInfoLoading(false)
    setLogModal(null)
    setLogLoading(false)
  }, [])

  const onViewInfo = useCallback(
    async (id: number, title: string) => {
      closeDetails()
      const request = detailsRequest.current
      setInfoLoading(true)
      setInfoTaskId(id)
      setInfoModal({ title, content: '' })
      try {
        const info = await getTaskMediaInfo(id)
        if (request === detailsRequest.current) setInfoModal({ title, content: info })
      } catch {
        if (request === detailsRequest.current) closeDetails()
      } finally {
        if (request === detailsRequest.current) setInfoLoading(false)
      }
    },
    [closeDetails, getTaskMediaInfo],
  )

  const onViewFailure = (task: RecordingTaskDto) => {
    if (!task.errorMessage) return
    closeDetails()
    setInfoTaskId(task.id)
    setInfoModal({ title: `录制失败 · ${task.displayName || `#${task.id}`}`, content: task.errorMessage, wrap: true })
  }

  const onViewLog = useCallback(async (id: number, title: string) => {
    closeDetails()
    const request = detailsRequest.current
    setLogLoading(true)
    setLogModal({ title: `${title} · 录制日志`, content: '', truncated: false })
    try {
      const data = await getTaskLog(id)
      if (request === detailsRequest.current) setLogModal({ title: `${title} · 录制日志`, content: data.content, truncated: data.truncated })
    } catch {
      if (request === detailsRequest.current) {
        closeDetails()
        toast.error('录制日志不存在或加载失败')
      }
    } finally {
      if (request === detailsRequest.current) setLogLoading(false)
    }
  }, [closeDetails])

  const openEndTimeEditor = useCallback((task: RecordingTaskDto) => {
    setTaskEditor(createTaskEditorSession(task, 'end'))
  }, [])

  const openTaskTimeEditor = useCallback((task: RecordingTaskDto) => {
    setTaskEditor(createTaskEditorSession(task, 'time'))
  }, [])

  const closeTaskEditor = (editor: TaskEditorSession | null) => {
    if (editor) updateTaskEditorSession(setTaskEditor, editor.token, () => null)
  }

  const updateEditorDraft = (editor: TaskEditorSession | null, patch: Partial<Pick<TaskEditorSession, 'displayName' | 'startTime' | 'endTime'>>) => {
    if (editor) {
      updateTaskEditorSession(setTaskEditor, editor.token, (current) => ({ ...current, ...patch, saveError: undefined }))
    }
  }

  const editPreview = (editor: TaskEditorSession) => {
    const current = tasks.find(task => task.id === editor.original.id)
    if (!current || (editor.pendingOnly && !canEditTaskTime(normalizeStatus(current.status)))) return null
    const edit = prepareTaskEdit(editor, current, now.getTime())
    if (edit.kind === 'end') return { taskId: current.id, endTime: edit.payload.endTime }
    if (edit.kind !== 'time' || (!edit.payload.startTime && !edit.payload.endTime)) return null
    return {
      taskId: current.id,
      startTime: edit.payload.startTime ?? current.startTime,
      endTime: edit.payload.endTime ?? current.endTime,
    }
  }

  const onSaveTaskEdit = async (editor: TaskEditorSession | null) => {
    if (!editor || editor.saving) return
    const current = tasks.find((task) => task.id === editor.original.id) ?? editor.original
    if ((editor.mode === 'time' || editor.pendingOnly) && !canEditTaskTime(normalizeStatus(current.status))) {
      toast.error('任务状态已变化，当前编辑已取消，请刷新后重试')
      closeTaskEditor(editor)
      await reloadTasks()
      return
    }

    const edit = prepareTaskEdit(editor, current, getNow().getTime())
    if (edit.kind === 'invalid') {
      toast.error(edit.message)
      return
    }
    if (edit.kind === 'unchanged') {
      closeTaskEditor(editor)
      return
    }

    const { token, original } = editor
    await saveTaskEditorSession(setTaskEditor, token, () => edit.kind === 'time'
      ? updateTaskTime(original.id, edit.payload)
      : updateTaskEndTime(original.id, edit.payload))
  }

  const onFollowAutoRec = async (task: RecordingTaskDto) => {
    await followAutoRecTask(task.id)
  }

  const addEndTimeMinutes = (minutes: number) => {
    if (!endEditor || !endEditTask) return
    const now = getNow()
    updateTaskEditorSession(setTaskEditor, endEditor.token, (current) => {
      const end = current.endTime
      const base = end && (!requiresFutureTaskEnd(endEditTask) || end > now) ? end : now
      return { ...current, endTime: new Date(base.getTime() + minutes * 60 * 1000), saveError: undefined }
    })
  }

  const onBulkExtend = async (minutes: number) => {
    if (extending || selectedLiveRecordingIds.length === 0) return
    setExtending(true)
    try {
      const result = await extendLiveTasks(selectedLiveRecordingIds, minutes)
      if (result.failed > 0) {
        toast.warning(`已延长 ${result.succeeded} 条任务，${result.failed} 条已无法延长`)
      } else {
        toast.success(`已将 ${result.succeeded} 条直播录制延长 ${minutes} 分钟`)
      }
      void reloadTasks()
    } catch {
      // 请求层统一显示错误。
    } finally {
      setExtending(false)
    }
  }

  const onBulkStop = async () => {
    const ids = [...selectedRecordingIds]
    setBulkStopConfirmOpen(false)
    if (ids.length === 0) {
      return
    }

    await stopTasks(ids)
    setSelectedTaskIds(new Set())
  }

  const onDelete = async (id: number) => {
    if (!await deleteTask(id)) return
    setSelectedTaskIds(previous => {
      if (!previous.has(id)) return previous
      const next = new Set(previous)
      next.delete(id)
      return next
    })
  }

  const onBulkDelete = async () => {
    const ids = [...selectedDeletableIds]
    setBulkDeleteConfirmOpen(false)
    if (ids.length === 0) {
      return
    }

    await deleteTasks(ids)
    setSelectedTaskIds(new Set())
  }

  const renderMobileActions = (task: RecordingTaskDto, display: TaskDisplay) => {
    const { normalizedStatus, showInfoActions, canEditEndTime, canEditTaskTime, canFollowAutoRec, canRetry } = display
    return (
      <div className="flex shrink-0 items-center gap-1">
        {canEditTaskTime && (
          <Button variant="ghost" size="icon" className="h-8 w-8" onClick={() => openTaskTimeEditor(task)} aria-label="编辑待启动任务">
            <Pencil className="h-4 w-4" />
          </Button>
        )}
        {normalizedStatus === 'Recording' && (
          <Button variant="ghost" size="icon" className="h-8 w-8 text-destructive" aria-label="停止任务"
            onClick={() => setStopConfirmOpen({ isOpen: true, taskId: task.id })}>
            <StopCircle className="h-4 w-4" />
          </Button>
        )}
        {canRetry && (
          <Button variant="ghost" size="sm" className="h-8 gap-1 px-1.5 text-xs" onClick={() => openRetry(task)}>
            <RefreshCw className="h-3.5 w-3.5" />重试
          </Button>
        )}
        {showInfoActions && !task.isSkipped && (
          <PlayLinkMenu path={getTaskPlayPath(task)} name={getTaskDownloadFileName(task)} />
        )}
        {(showInfoActions || canEditEndTime || normalizedStatus === 'Pending') && (
          <DropdownMenu>
            <DropdownMenuTrigger asChild>
              <Button variant="ghost" size="icon" className="h-8 w-8" aria-label={`任务 #${task.id} 更多操作`}>
                <EllipsisVertical className="h-4 w-4" />
              </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end" className="max-w-[85vw]">
              <DropdownMenuLabel className="break-words">#{task.id} · {task.displayName || task.taskName}</DropdownMenuLabel>
              {canFollowAutoRec && <DropdownMenuItem onSelect={() => void onFollowAutoRec(task)}>恢复跟随节目表</DropdownMenuItem>}
              {canEditEndTime && <DropdownMenuItem onSelect={() => openEndTimeEditor(task)}>修改结束时间</DropdownMenuItem>}
              {normalizedStatus === 'Pending' && (
                <DropdownMenuItem onSelect={() => setCancelTarget(task)}>
                  {isAutoRetry(task) ? '取消自动重试' : '取消任务'}
                </DropdownMenuItem>
              )}
              {normalizedStatus === 'Completed' && !task.isSkipped && (
                <DropdownMenuItem onSelect={() => openTaskCopy(task)}>使用相同参数新建任务</DropdownMenuItem>
              )}
              {showInfoActions && !task.isSkipped && (
                <>
                  <DropdownMenuItem onSelect={() => void onViewInfo(task.id, task.displayName || `Task ${task.id}`)}>查看详情</DropdownMenuItem>
                  <DropdownMenuItem asChild>
                    <a href={getTaskDownloadUrl(task)} target="_blank" rel="noreferrer">下载文件</a>
                  </DropdownMenuItem>
                </>
              )}
              {showInfoActions && (
                <DropdownMenuItem className="text-destructive" onSelect={() => setDeleteConfirmOpen({ isOpen: true, taskId: task.id })}>
                  删除记录
                </DropdownMenuItem>
              )}
            </DropdownMenuContent>
          </DropdownMenu>
        )}
      </div>
    )
  }

  return (
    <div className="space-y-2 sm:space-y-6">
      <div className={cn('flex items-center justify-between gap-4', !totalBitrateKbps && 'hidden sm:flex')}>
          <Button onClick={() => setCreateOpen(true)} className="hidden sm:flex">
            <Plus className="mr-2 h-4 w-4" />
            新建录制任务
          </Button>
          
          <div className="flex items-center gap-2 text-sm bg-card p-2 px-4 rounded-full border shadow-sm">
            <span className="text-muted-foreground">实时写入速率</span>
            <span className={cn("font-mono font-bold", totalBitrateKbps > 0 ? "text-green-500" : "text-muted-foreground")}>
                {totalBitrateKbps > 0 ? `${totalBitrateKbps.toFixed(1)} kbps` : '无录制任务'}
            </span>
          </div>
      </div>

      <Card>
        <Tabs
          value={activeTab}
          onValueChange={resetFilters}
        >
          <CardHeader className="flex flex-row flex-nowrap items-center gap-2 space-y-0 border-b p-2 sm:flex-wrap sm:gap-3 sm:px-6 sm:py-3">
            <CardTitle className="hidden text-lg font-medium sm:block">{showTimeline ? '录制时间轴' : '任务列表'}</CardTitle>
            <span className="hidden text-xs text-muted-foreground sm:order-last sm:ml-auto sm:block">共 {tasks.length + historyTotal} 条</span>
            <TabsList className="grid h-auto w-full grid-cols-2 gap-1 sm:order-none sm:inline-flex sm:w-auto">
              {(Object.keys(taskTabs) as TaskTab[]).map((tab) => (
                <TabsTrigger
                  key={tab}
                  value={tab}
                  className="w-full justify-center gap-2 px-2 py-1.5 text-xs sm:w-auto sm:px-3 sm:text-sm"
                >
                  {taskTabs[tab].label}
                  <span
                    className={cn(
                      "min-w-[20px] rounded-full px-1.5 py-0.5 text-center font-mono text-[10px] tabular-nums",
                      activeTab === tab
                        ? "bg-primary/10 text-primary"
                        : "bg-background/70 text-muted-foreground",
                    )}
                  >
                    {taskCounts[tab]}
                  </span>
                </TabsTrigger>
              ))}
            </TabsList>
            {!showTimeline && <TableLayoutMenu layout={layout} />}
            <Button size="icon" className="h-9 w-9 shrink-0 sm:hidden" aria-label="新建录制任务" onClick={() => setCreateOpen(true)}>
              <Plus className="h-4 w-4" />
            </Button>
          </CardHeader>
          <CardContent className="p-0">
            <TabsContent value={activeTab} className="m-0">
              {linkedTaskId === null && (
                <div className="flex flex-wrap items-center gap-2 border-b p-2 sm:px-4 sm:py-3">
                  <Input type="search" className="h-9 min-w-32 flex-1 sm:max-w-sm" placeholder="搜索任务、频道或 ID"
                    aria-label="搜索任务、频道或 ID" value={filters.query} onChange={event => updateFilter('q', event.target.value)} />
                  <Button size="sm" variant={filterCount ? 'secondary' : 'outline'} className="sm:hidden"
                    aria-expanded={showFilters} onClick={() => setShowFilters(!showFilters)}>
                    筛选{filterCount > 0 && ` (${filterCount})`}
                  </Button>
                  {activeTab === 'active' && (
                    <Button size="sm" variant="outline" onClick={toggleView} className="sm:order-last sm:ml-auto">
                      {showTimeline ? <><List />列表</> : <><GanttChart />时间轴</>}
                    </Button>
                  )}
                  <div className={cn('w-full flex-wrap items-center gap-2 sm:contents', showFilters ? 'flex' : 'hidden')}>
                    <select aria-label="任务状态" className="h-9 rounded-md border bg-card px-2 text-sm"
                      value={filters.status ?? ''} onChange={event => updateFilter('status', event.target.value)}>
                      <option value="">全部状态</option>
                      {tabStatuses[activeTab].map(status => <option key={status} value={status}>{statusLabel[status]}</option>)}
                    </select>
                    <select aria-label="任务来源" className="h-9 rounded-md border bg-card px-2 text-sm"
                      value={filters.source ?? ''} onChange={event => updateFilter('source', event.target.value)}>
                      <option value="">全部来源</option>
                      <option value="manual">手动录制</option>
                      <option value="timer">定时规则</option>
                      <option value="auto">EPG 自动录制</option>
                    </select>
                    {!showTimeline && (
                      <select aria-label="任务时间" className="h-9 rounded-md border bg-card px-2 text-sm"
                        value={filters.range ?? ''} onChange={event => updateFilter('range', event.target.value)}>
                        <option value="">全部时间</option>
                        {activeTab === 'active' ? <option value="next">24 小时内开录</option> : <option value="recent">近 24 小时结束</option>}
                        <option value="today">今天</option>
                        <option value="yesterday">昨天</option>
                        <option value="week">近 7 天</option>
                        <option value="custom">自定义日期</option>
                      </select>
                    )}
                    {hasFilters && <Button size="sm" variant="ghost" onClick={() => {
                      if (!showTimeline) return resetFilters(activeTab)
                      const next = new URLSearchParams(searchParams)
                      for (const key of ['q', 'source', 'status', 'range', 'start', 'end']) next.delete(key)
                      setSearchParams(next, { replace: true })
                    }}>重置</Button>}
                    {filters.range === 'custom' && (
                      <div className="flex w-full flex-wrap items-center gap-2 text-xs text-muted-foreground">
                        {activeTab === 'active' ? '计划开始' : '任务结束'}
                        <Input type="date" className="h-9 w-36" aria-label="起始日期" max={filters.end} value={filters.start}
                          onChange={event => updateFilter('start', event.target.value)} />
                        至
                        <Input type="date" className="h-9 w-36" aria-label="截止日期" min={filters.start} value={filters.end}
                          onChange={event => updateFilter('end', event.target.value)} />
                      </div>
                    )}
                  </div>
                </div>
              )}
              {linkedTaskId !== null && (
                <div className="border-b px-4 py-2">
                  <Button size="sm" variant="outline" onClick={() => timeline ? updateFilter('task', '') : resetFilters(activeTab)}>
                    {timeline ? '返回时间轴' : '返回全部任务'}
                  </Button>
                </div>
              )}
              {showTimeline ? (
                <TaskTimeline tasks={visibleTasks} now={now} runtime={runtime} onDate={date => updateFilter('date', date)} />
              ) : <>
              <div className={cn('flex flex-wrap items-center justify-between gap-2 border-b bg-muted/20 px-4 py-2',
                !selectedCount && (pagedTasks.length ? 'lg:hidden' : 'hidden'))}>
                <div className="flex items-center gap-3">
                  <label className="flex items-center gap-2 text-xs text-muted-foreground lg:hidden">
                    <input
                      type="checkbox"
                      className="h-4 w-4 accent-primary"
                      checked={allPageSelected}
                      ref={(input) => {
                        if (input) input.indeterminate = somePageSelected
                      }}
                      onChange={togglePageSelection}
                      aria-label="全选当前页任务"
                    />
                    全选本页
                  </label>
                  {selectedCount > 0 && <span className="text-xs text-muted-foreground">已选 {selectedCount} 项</span>}
                </div>
                {selectedCount > 0 && (
                  <div className="flex flex-wrap items-center gap-1.5">
                    {selectedLiveRecordingIds.length > 0 && (
                      <DropdownMenu>
                        <DropdownMenuTrigger asChild>
                          <Button type="button" variant="outline" size="sm" className="h-8" disabled={extending}>
                            <CalendarClock className="mr-1 h-3.5 w-3.5" />
                            {extending ? '正在延长…' : '批量延长'}
                          </Button>
                        </DropdownMenuTrigger>
                        <DropdownMenuContent align="end">
                          <DropdownMenuLabel>选中的 {selectedLiveRecordingIds.length} 条直播录制</DropdownMenuLabel>
                          {[5, 15, 30].map((minutes) => (
                            <DropdownMenuItem key={minutes} onSelect={() => void onBulkExtend(minutes)}>延长 {minutes} 分钟</DropdownMenuItem>
                          ))}
                        </DropdownMenuContent>
                      </DropdownMenu>
                    )}
                    {selectedRecordingIds.length > 0 && (
                      <Button
                        type="button"
                        variant="outline"
                        size="sm"
                        className="h-8"
                        onClick={() => setBulkStopConfirmOpen(true)}
                        title="仅停止正在录制的任务"
                      >
                        <StopCircle className="mr-1 h-3.5 w-3.5" />
                        停止录制
                      </Button>
                    )}
                    {selectedDeletableIds.length > 0 && (
                      <Button
                        type="button"
                        variant="outline"
                        size="sm"
                        className="h-8"
                        onClick={() => setBulkDeleteConfirmOpen(true)}
                        title="删除任务记录；等待中的任务会被取消，录像文件不会删除"
                      >
                        <Trash2 className="mr-1 h-3.5 w-3.5" />
                        删除记录
                      </Button>
                    )}
                    <Button
                      type="button"
                      variant="ghost"
                      size="sm"
                      className="h-8"
                      onClick={clearSelection}
                    >
                      取消选择
                    </Button>
                  </div>
                )}
              </div>
              <div className="hidden rounded-md lg:block">
                <ResizableTable layout={layout}>
                  <TableHeader>
                    <TableRow className="bg-card hover:bg-muted">
                        <TableHead>
                            <input
                                type="checkbox"
                                className="h-4 w-4 accent-primary"
                                checked={allPageSelected}
                                ref={(input) => {
                                    if (input) input.indeterminate = somePageSelected
                                }}
                                onChange={togglePageSelection}
                                aria-label="全选当前页任务"
                            />
                        </TableHead>
                        <ResizableTableHead columnId="id" />
                        <ResizableTableHead columnId="status" />
                        <ResizableTableHead columnId="displayName" />
                        <ResizableTableHead columnId="channel" />
                        <ResizableTableHead columnId="time" />
                        <ResizableTableHead columnId="duration" />
                        <ResizableTableHead columnId="size" />
                        <ResizableTableHead columnId="tsCheck" />
                        <TableHead className="sticky right-0 z-20 bg-inherit text-right shadow-[-1px_0_hsl(var(--border))]">操作</TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {pagedTasks.length === 0 ? (
                        <TableRow>
                            <TableCell colSpan={layout.visibleColumns.length} className="h-24 text-center">
                                {emptyMessage}
                            </TableCell>
                        </TableRow>
                    ) : (
                        pagedTasks.map((task) => {
                            const {
                                normalizedStatus,
                                start,
                                startedAt,
                                displayStart,
                                plannedDuration,
                                recordedDuration,
                                progress,
                                bitrateDisplay,
                                showInfoActions,
                                canEditEndTime,
                                canEditTaskTime,
                                canFollowAutoRec,
                                canRetry,
                                activeRetry,
                            } = getTaskDisplay(task, now.getTime(), retries)
                            const channel = channels.find((item) => item.id === task.channelId)
                            const autoRecRule = autoRecRules.find((rule) => rule.id === task.autoRecRuleId)
                            const selected = selectedTaskIds.has(task.id)

                            return (
                                <TableRow key={task.id} className={cn('bg-card hover:bg-muted', selected && 'bg-accent')}>
                                    <TableCell>
                                        <input
                                            type="checkbox"
                                            className="h-4 w-4 accent-primary"
                                            checked={selected}
                                            onChange={() => toggleTaskSelection(task.id)}
                                            aria-label={`选择任务 ${task.displayName || task.id}`}
                                        />
                                    </TableCell>
                                    <TableCell className="font-mono text-xs">{task.id}</TableCell>
                                    <TableCell>
                                        <TaskStatusBadge status={normalizedStatus} skipped={task.isSkipped} />
                                        <TaskStatusDetail task={task} status={normalizedStatus} runtime={runtime} onViewFailure={onViewFailure} />
                                    </TableCell>
                                    <TableCell>
                                        <div className="font-medium truncate max-w-full" title={task.displayName || '--'}>
                                            {task.displayName || '--'}
                                        </div>
                                        <TaskRetryInfo task={task} linkParent activeRetry={activeRetry} />
                                        {task.autoRecRuleId != null && (
                                            <div className="mt-1 flex flex-wrap gap-1">
                                                <Badge variant="outline" className="gap-1 px-1 py-0 text-[10px]">
                                                    <Sparkles className="h-2.5 w-2.5" />
                                                    自动{autoRecRule ? ` · ${autoRecRule.name}` : ''}
                                                </Badge>
                                                {task.autoRecOverride && (
                                                    <Badge variant="secondary" className="px-1 py-0 text-[10px]">已手动调整</Badge>
                                                )}
                                            </div>
                                        )}
                                    </TableCell>
                                    <ResizableTableCell columnId="channel">
                                        <div className="flex min-w-0 flex-col gap-0.5 text-sm text-muted-foreground" title={`${task.channelId} - ${task.channelName}`}>
                                            <span className="truncate">{task.channelId} - {task.channelName}</span>
                                            {(channel || task.isLive || task.timerId) && (
                                                <div className="flex flex-wrap items-center gap-1">
                                                    {channel && <ChannelProtocolBadge url={channel.url} />}
                                                    {task.isLive && (
                                                        <Badge variant="outline" className="shrink-0 px-1 py-0 text-[10px]">直播</Badge>
                                                    )}
                                                    {task.timerId && (
                                                        <Badge variant="outline" className="shrink-0 px-1 py-0 text-[10px]">定时</Badge>
                                                    )}
                                                </div>
                                            )}
                                        </div>
                                    </ResizableTableCell>
                                    <ResizableTableCell columnId="time">
                                        <div
                                            className="flex flex-col text-xs text-muted-foreground"
                                            title={task.isLive && displayStart !== start
                                                ? Number.isFinite(startedAt)
                                                    ? `实际开始；预约开始：${formatDateTime(new Date(start))}`
                                                    : `预计开始；预约开始：${formatDateTime(new Date(start))}`
                                                : undefined}
                                        >
                                            <span className="whitespace-nowrap">{formatDateTime(new Date(displayStart))}</span>
                                            <span className="whitespace-nowrap">{formatDateTime(new Date(task.endTime))}</span>
                                        </div>
                                    </ResizableTableCell>
                                    <ResizableTableCell columnId="duration">
                                        <TaskProgress
                                            recordedDuration={recordedDuration}
                                            plannedDuration={plannedDuration}
                                            progress={progress}
                                            status={normalizedStatus}
                                        />
                                    </ResizableTableCell>
                                    <ResizableTableCell columnId="size">
                                        <div className="flex flex-col text-xs w-full">
                                            <span className="font-mono whitespace-nowrap">{bitrateDisplay}</span>
                                            <span className="text-muted-foreground whitespace-nowrap">{formatBytes(task.bytesWritten)}</span>
                                        </div>
                                    </ResizableTableCell>
                                    <ResizableTableCell columnId="tsCheck">
                                        <TooltipProvider>
                                            <Tooltip>
                                                <TooltipTrigger asChild>
                                                    <div
                                                        className={cn(
                                                            'flex w-full flex-col gap-1 text-xs',
                                                            canOpenTsCheck(task, normalizedStatus) ? 'cursor-pointer' : 'cursor-default',
                                                        )}
                                                        tabIndex={0}
                                                        role={canOpenTsCheck(task, normalizedStatus) ? 'button' : undefined}
                                                        aria-haspopup={canOpenTsCheck(task, normalizedStatus) ? 'dialog' : undefined}
                                                        aria-label="TS 检测详情"
                                                        onClick={() => {
                                                            if (canOpenTsCheck(task, normalizedStatus)) {
                                                                setTsDialogTaskId(task.id)
                                                            }
                                                        }}
                                                        onKeyDown={(event) => {
                                                            if (canOpenTsCheck(task, normalizedStatus) && (event.key === 'Enter' || event.key === ' ')) {
                                                                event.preventDefault()
                                                                setTsDialogTaskId(task.id)
                                                            }
                                                        }}
                                                    >
                                                        <div className="flex min-w-0 items-center gap-1.5">
                                                            <Badge
                                                                variant="outline"
                                                                className={cn('shrink-0 text-[10px]', tsVerdictClass(task.tsCheck?.verdict))}
                                                            >
                                                                {task.tsCheck
                                                                    ? tsVerdictLabel[task.tsCheck.verdict] ?? '未知'
                                                                    : normalizedStatus === 'Recording'
                                                                        ? '检测中'
                                                                        : '--'}
                                                            </Badge>
                                                            <span className="min-w-0 flex-1 truncate font-mono text-[10px] text-muted-foreground">
                                                                {task.tsCheck
                                                                    ? tsCodecText(task.tsCheck)
                                                                    : normalizedStatus === 'Recording'
                                                                        ? '等待数据'
                                                                        : '--'}
                                                            </span>
                                                            {task.tsCheck && (
                                                                <Info className="h-3 w-3 shrink-0 text-muted-foreground/60" />
                                                            )}
                                                        </div>
                                                        {task.tsCheck && (
                                                            <span className="text-[10px] text-muted-foreground">
                                                                错误 {task.tsCheck.errorCount} · 警告 {task.tsCheck.warningCount}
                                                            </span>
                                                        )}
                                                    </div>
                                                </TooltipTrigger>
                                                {task.tsCheck && (
                                                    <TooltipContent side="top" align="start" className="max-w-[260px] space-y-1 text-xs">
                                                        <div className="font-medium">
                                                            TS 检测：{tsVerdictLabel[task.tsCheck.verdict] ?? '未知'} · 错误 {task.tsCheck.errorCount} · 警告 {task.tsCheck.warningCount}
                                                        </div>
                                                        <div>视频：{tsTrackText(task.tsCheck.videoTracks, task.tsCheck.video)} · 音频：{tsTrackText(task.tsCheck.audioTracks, task.tsCheck.audio)}</div>
                                                        <div>码率 {task.tsCheck.bitrateKbps.toFixed(0)} kbps</div>
                                                        <div className="text-muted-foreground">点击查看完整扫描结果</div>
                                                    </TooltipContent>
                                                )}
                                            </Tooltip>
                                        </TooltipProvider>
                                    </ResizableTableCell>
                                    <TableCell className="sticky right-0 z-10 bg-inherit text-right shadow-[-1px_0_hsl(var(--border))]">
                                        <div className="flex justify-end gap-1">
                                            {canEditEndTime && (
                                                <TooltipProvider>
                                                    <Tooltip>
                                                        <TooltipTrigger asChild>
                                                            <Button
                                                                variant="ghost"
                                                                size="icon"
                                                                className="h-8 w-8"
                                                                onClick={() => openEndTimeEditor(task)}
                                                            >
                                                                <CalendarClock className="h-4 w-4" />
                                                                <span className="sr-only">修改结束时间</span>
                                                            </Button>
                                                        </TooltipTrigger>
                                                        <TooltipContent>
                                                            <p>修改结束时间</p>
                                                        </TooltipContent>
                                                    </Tooltip>
                                                </TooltipProvider>
                                            )}
                                            {canEditTaskTime && (
                                                <TooltipProvider>
                                                    <Tooltip>
                                                        <TooltipTrigger asChild>
                                                            <Button
                                                                variant="ghost"
                                                                size="icon"
                                                                className="h-8 w-8"
                                                                onClick={() => openTaskTimeEditor(task)}
                                                            >
                                                                <Pencil className="h-4 w-4" />
                                                                <span className="sr-only">编辑待启动任务</span>
                                                            </Button>
                                                        </TooltipTrigger>
                                                        <TooltipContent>
                                                            <p>编辑时间和任务名称</p>
                                                        </TooltipContent>
                                                    </Tooltip>
                                                </TooltipProvider>
                                            )}
                                            {canFollowAutoRec && (
                                                <TooltipProvider>
                                                    <Tooltip>
                                                        <TooltipTrigger asChild>
                                                            <Button
                                                                variant="ghost"
                                                                size="icon"
                                                                className="h-8 w-8"
                                                                onClick={() => void onFollowAutoRec(task)}
                                                            >
                                                                <RefreshCw className="h-4 w-4" />
                                                                <span className="sr-only">恢复跟随节目表</span>
                                                            </Button>
                                                        </TooltipTrigger>
                                                        <TooltipContent>
                                                            <p>恢复跟随节目表</p>
                                                        </TooltipContent>
                                                    </Tooltip>
                                                </TooltipProvider>
                                            )}
                                            {normalizedStatus === 'Recording' && (
                                                <TooltipProvider>
                                                    <Tooltip>
                                                        <TooltipTrigger asChild>
                                                            <Button
                                                                variant="ghost"
                                                                size="icon"
                                                                className="h-8 w-8 text-destructive hover:text-destructive hover:bg-destructive/10"
                                                                onClick={() => setStopConfirmOpen({ isOpen: true, taskId: task.id })}
                                                            >
                                                                <StopCircle className="h-4 w-4" />
                                                                <span className="sr-only">Stop</span>
                                                            </Button>
                                                        </TooltipTrigger>
                                                        <TooltipContent>
                                                            <p>停止任务</p>
                                                        </TooltipContent>
                                                    </Tooltip>
                                                </TooltipProvider>
                                            )}
                                            {normalizedStatus === 'Pending' && (
                                                <TooltipProvider>
                                                    <Tooltip>
                                                        <TooltipTrigger asChild>
                                                            <Button
                                                                variant="ghost"
                                                                size="icon"
                                                                className="h-8 w-8 text-destructive hover:text-destructive hover:bg-destructive/10"
                                                                onClick={() => setCancelTarget(task)}
                                                            >
                                                                <Ban className="h-4 w-4" />
                                                                <span className="sr-only">{isAutoRetry(task) ? '取消自动重试' : '取消任务'}</span>
                                                            </Button>
                                                        </TooltipTrigger>
                                                        <TooltipContent>
                                                            <p>{isAutoRetry(task) ? '取消自动重试' : '取消任务'}</p>
                                                        </TooltipContent>
                                                    </Tooltip>
                                                </TooltipProvider>
                                            )}
                                            {showInfoActions && (
                                                <>
                                                    {canRetry && (
                                                        <TooltipProvider>
                                                            <Tooltip>
                                                                <TooltipTrigger asChild>
                                                                    <Button variant="ghost" size="icon" className="h-8 w-8" onClick={() => openRetry(task)}>
                                                                        <RefreshCw className="h-4 w-4" />
                                                                        <span className="sr-only">Retry</span>
                                                                    </Button>
                                                                </TooltipTrigger>
                                                                <TooltipContent>
                                                                    <p>重试任务</p>
                                                                </TooltipContent>
                                                            </Tooltip>
                                                        </TooltipProvider>
                                                    )}
                                                    {normalizedStatus === 'Completed' && !task.isSkipped && (
                                                        <TooltipProvider>
                                                            <Tooltip>
                                                                <TooltipTrigger asChild>
                                                                    <Button variant="ghost" size="icon" className="h-8 w-8" onClick={() => openTaskCopy(task)}>
                                                                        <Copy className="h-4 w-4" />
                                                                        <span className="sr-only">使用相同参数新建任务</span>
                                                                    </Button>
                                                                </TooltipTrigger>
                                                                <TooltipContent>
                                                                    <p>使用相同参数新建任务</p>
                                                                </TooltipContent>
                                                            </Tooltip>
                                                        </TooltipProvider>
                                                    )}
                                                    {!task.isSkipped && (
                                                        <>
                                                            <TooltipProvider>
                                                                <Tooltip>
                                                                    <TooltipTrigger asChild>
                                                                        <Button variant="ghost" size="icon" className="h-8 w-8" onClick={() => onViewInfo(task.id, task.displayName || `Task ${task.id}`)}>
                                                                            <Info className="h-4 w-4" />
                                                                            <span className="sr-only">Info</span>
                                                                        </Button>
                                                                    </TooltipTrigger>
                                                                    <TooltipContent>
                                                                        <p>查看详情</p>
                                                                    </TooltipContent>
                                                                </Tooltip>
                                                            </TooltipProvider>

                                                            <PlayLinkMenu path={getTaskPlayPath(task)} name={getTaskDownloadFileName(task)} />

                                                            <TooltipProvider>
                                                                <Tooltip>
                                                                    <TooltipTrigger asChild>
                                                                        <Button variant="ghost" size="icon" className="h-8 w-8" asChild>
                                                                            <a href={getTaskDownloadUrl(task)} target="_blank" rel="noreferrer">
                                                                                <Download className="h-4 w-4" />
                                                                                <span className="sr-only">Download</span>
                                                                            </a>
                                                                        </Button>
                                                                    </TooltipTrigger>
                                                                    <TooltipContent>
                                                                        <p>下载文件</p>
                                                                    </TooltipContent>
                                                                </Tooltip>
                                                            </TooltipProvider>
                                                        </>
                                                    )}

                                                    <TooltipProvider>
                                                        <Tooltip>
                                                            <TooltipTrigger asChild>
                                                                <Button 
                                                                    variant="ghost" 
                                                                    size="icon" 
                                                                    className="h-8 w-8 text-destructive hover:text-destructive hover:bg-destructive/10"
                                                                    onClick={() => setDeleteConfirmOpen({ isOpen: true, taskId: task.id })}
                                                                >
                                                                    <Trash2 className="h-4 w-4" />
                                                                    <span className="sr-only">Delete</span>
                                                                </Button>
                                                            </TooltipTrigger>
                                                            <TooltipContent>
                                                                <p>删除记录</p>
                                                            </TooltipContent>
                                                        </Tooltip>
                                                    </TooltipProvider>
                                                </>
                                            )}
                                        </div>
                                    </TableCell>
                                </TableRow>
                            )
                        })
                    )}
                  </TableBody>
                </ResizableTable>
              </div>
          <div className="lg:hidden">
            {pagedTasks.length === 0 ? (
              <div className="flex h-28 items-center justify-center px-4 text-center text-sm text-muted-foreground">
                {emptyMessage}
              </div>
            ) : (
              <div className="divide-y">
                {pagedTasks.map((task) => {
                  const display = getTaskDisplay(task, now.getTime(), retries)
                  const normalizedStatus = display.normalizedStatus
                  const channel = channels.find((item) => item.id === task.channelId)
                  const autoRecRule = autoRecRules.find((rule) => rule.id === task.autoRecRuleId)
                  const selected = selectedTaskIds.has(task.id)
                  const start = formatDateTime(new Date(display.displayStart))
                  const end = formatDateTime(new Date(task.endTime))
                  const untilStart = display.start - now.getTime()
                  const reason = runtime?.pendingReasons[task.id]
                  const showStartCountdown = untilStart > 0 && !isAutoRetry(task) && (!reason || reason === 'scheduled')
                  return (
                    <div key={task.id} className={cn('space-y-1 p-3 text-xs', selected && 'bg-primary/5')}>
                      <div className="flex items-center gap-2">
                        <input type="checkbox" className="h-4 w-4 shrink-0 accent-primary" checked={selected}
                          onChange={() => toggleTaskSelection(task.id)} aria-label={`选择任务 ${task.displayName || task.id}`} />
                        <TaskStatusBadge status={normalizedStatus} skipped={task.isSkipped} />
                        <span className="min-w-0 flex-1 truncate text-sm font-medium">{task.displayName || task.taskName}</span>
                        <span className="text-muted-foreground">#{task.id}</span>
                      </div>
                      <div className="flex min-w-0 items-center gap-1.5 text-muted-foreground">
                        <span className="truncate">{task.channelName}</span>
                        {channel && <ChannelProtocolBadge url={channel.url} />}
                        {task.isLive && <span className="shrink-0">直播</span>}
                        {task.timerId != null && <span className="shrink-0">定时</span>}
                        {task.autoRecRuleId != null && (
                          <span className="truncate">自动 · {autoRecRule?.name ?? task.autoRecRuleId}{task.autoRecOverride && ' · 已手动调整'}</span>
                        )}
                      </div>
                      <TaskRetryInfo task={task} linkParent activeRetry={display.activeRetry} />
                      <div className="tabular-nums text-muted-foreground" title={`${start} – ${end}`}>
                        {start.slice(0, 16)} – {start.slice(0, 10) === end.slice(0, 10) ? end.slice(11, 16) : end.slice(0, 16)}
                      </div>
                      {normalizedStatus === 'Failed' && task.errorMessage && (
                        <button className="block w-full truncate text-left text-destructive" onClick={() => onViewFailure(task)}>
                          {task.errorMessage}
                        </button>
                      )}
                      {normalizedStatus === 'Recording' && (
                        <>
                          <TaskStatusDetail task={task} status={normalizedStatus} runtime={runtime} onViewFailure={onViewFailure} />
                          <TaskProgress recordedDuration={display.recordedDuration} plannedDuration={display.plannedDuration}
                            progress={display.progress} status={normalizedStatus} />
                        </>
                      )}
                      <div className="flex items-center justify-between gap-1">
                        <div className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 tabular-nums">
                          {normalizedStatus === 'Pending' ? (
                            <>
                              <span>{showStartCountdown
                                ? `${formatDuration(untilStart)} 后开始`
                                : pendingLabel(task, reason ?? 'dispatch', now.getTime())}</span>
                              <span className="text-muted-foreground">预计 {formatDuration(display.plannedDuration)}</span>
                            </>
                          ) : (
                            <>
                              {normalizedStatus === 'Recording' && <span>{display.bitrateDisplay}</span>}
                              {display.showInfoActions && display.recordedDuration != null && display.recordedDuration > 0 && (
                                <span>{formatDuration(display.recordedDuration)}</span>
                              )}
                              {task.bytesWritten > 0 && <span>{formatBytes(task.bytesWritten)}</span>}
                              {canOpenTsCheck(task, normalizedStatus) && (
                                <button className={cn('rounded border px-1.5 py-0.5', tsVerdictClass(task.tsCheck?.verdict))}
                                  aria-haspopup="dialog" onClick={() => setTsDialogTaskId(task.id)}>
                                  TS {task.tsCheck ? tsVerdictLabel[task.tsCheck.verdict] ?? '未知' : '检测中'}
                                </button>
                              )}
                            </>
                          )}
                        </div>
                        {renderMobileActions(task, display)}
                      </div>
                    </div>
                  )
                })}
              </div>
            )}
          </div>
          <div className="flex flex-wrap items-center justify-between gap-3 border-t px-4 py-3 text-sm">
            <span className="text-muted-foreground">
              <span className="hidden sm:inline">
                {total === 0
                  ? '共 0 条'
                  : `第 ${rangeStart}-${rangeEnd} 条，共 ${total} 条`}
              </span>
              <span className="sm:hidden">共 {total} 条</span>
            </span>
            <div className="ml-auto flex flex-wrap items-center gap-2">
              <span className="hidden whitespace-nowrap text-xs text-muted-foreground sm:inline">每页 {PAGE_SIZE} 条</span>
              <Button
                type="button"
                variant="outline"
                size="sm"
                className="h-8"
                onClick={() => setPage(Math.max(1, currentPage - 1))}
                disabled={currentPage <= 1}
              >
                <ChevronLeft className="mr-1 h-4 w-4" />
                上一页
              </Button>
              <span className="min-w-[76px] text-center text-xs text-muted-foreground">
                第 {currentPage} / {totalPages} 页
              </span>
              <Button
                type="button"
                variant="outline"
                size="sm"
                className="h-8"
                onClick={() => setPage(Math.min(totalPages, currentPage + 1))}
                disabled={currentPage >= totalPages}
              >
                下一页
                <ChevronRight className="ml-1 h-4 w-4" />
              </Button>
            </div>
          </div>
              </>}
          </TabsContent>
          </CardContent>
        </Tabs>
      </Card>

      <AlertDialog open={deleteConfirmOpen.isOpen} onOpenChange={(open) => !open && setDeleteConfirmOpen({ isOpen: false, taskId: null })}>
        <AlertDialogContent>
            <AlertDialogHeader>
                <AlertDialogTitle>确认删除记录？</AlertDialogTitle>
                <AlertDialogDescription>
                    此操作无法撤销。
                </AlertDialogDescription>
            </AlertDialogHeader>
            <AlertDialogFooter>
                <AlertDialogCancel>取消</AlertDialogCancel>
                <AlertDialogAction 
                    onClick={() => {
                        if (deleteConfirmOpen.taskId != null) void onDelete(deleteConfirmOpen.taskId)
                        setDeleteConfirmOpen({ isOpen: false, taskId: null })
                    }} 
                    className="bg-destructive hover:bg-destructive/90"
                >
                    删除
                </AlertDialogAction>
            </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <AlertDialog open={stopConfirmOpen.isOpen} onOpenChange={(open) => !open && setStopConfirmOpen({ isOpen: false, taskId: null })}>
        <AlertDialogContent>
            <AlertDialogHeader>
                <AlertDialogTitle>确认停止录制？</AlertDialogTitle>
                <AlertDialogDescription>
                    此操作将立即停止当前录制任务。
                </AlertDialogDescription>
            </AlertDialogHeader>
            <AlertDialogFooter>
                <AlertDialogCancel>取消</AlertDialogCancel>
                <AlertDialogAction
                    onClick={() => {
                        if (stopConfirmOpen.taskId) stopTask(stopConfirmOpen.taskId)
                        setStopConfirmOpen({ isOpen: false, taskId: null })
                    }}
                    className="bg-destructive hover:bg-destructive/90"
                >
                    停止
                </AlertDialogAction>
            </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <AlertDialog open={bulkStopConfirmOpen} onOpenChange={setBulkStopConfirmOpen}>
        <AlertDialogContent>
            <AlertDialogHeader>
                <AlertDialogTitle>确认批量停止录制？</AlertDialogTitle>
                <AlertDialogDescription>
                    将向 {selectedRecordingIds.length} 个正在录制的任务发送停止请求；选中的其他状态任务不会受影响。
                </AlertDialogDescription>
            </AlertDialogHeader>
            <AlertDialogFooter>
                <AlertDialogCancel>取消</AlertDialogCancel>
                <AlertDialogAction
                    onClick={() => void onBulkStop()}
                    className="bg-destructive hover:bg-destructive/90"
                >
                    停止录制
                </AlertDialogAction>
            </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <AlertDialog open={bulkDeleteConfirmOpen} onOpenChange={setBulkDeleteConfirmOpen}>
        <AlertDialogContent>
            <AlertDialogHeader>
                <AlertDialogTitle>确认批量删除记录？</AlertDialogTitle>
                <AlertDialogDescription>
                    将删除 {selectedDeletableIds.length} 条任务记录；等待中的任务会被取消，录像文件不会被删除。正在录制的任务会被跳过。
                </AlertDialogDescription>
            </AlertDialogHeader>
            <AlertDialogFooter>
                <AlertDialogCancel>取消</AlertDialogCancel>
                <AlertDialogAction
                    onClick={() => void onBulkDelete()}
                    className="bg-destructive hover:bg-destructive/90"
                >
                    删除记录
                </AlertDialogAction>
            </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      {cancelTarget && <CancelTaskDialog task={cancelTarget} onClose={() => setCancelTarget(null)} />}

      <AlertDialog open={retryTarget !== null} onOpenChange={(open) => { if (!open && !retrySubmitting) setRetryTarget(null) }}>
        <AlertDialogContent>
            <AlertDialogHeader>
                <AlertDialogTitle>确认重试任务？</AlertDialogTitle>
                <AlertDialogDescription>
                    {existingRetry
                      ? `已有重试任务 #${existingRetry.id} 在等待或录制，无需重复创建。`
                      : '将按原时间段创建新任务并另写新文件，保留原任务记录和录像。'}
                </AlertDialogDescription>
            </AlertDialogHeader>
            <AlertDialogFooter>
                <AlertDialogCancel disabled={retrySubmitting}>取消</AlertDialogCancel>
                <AlertDialogAction
                    disabled={retrySubmitting || Boolean(existingRetry)}
                    onClick={(event) => {
                      event.preventDefault()
                      void confirmRetry()
                    }}
                >
                    {retrySubmitting ? '创建中…' : '继续重试'}
                </AlertDialogAction>
            </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <TaskFormDialog open={createOpen} onOpenChange={setCreateOpen} />
      {copyTaskInitialValues && (
        <TaskFormDialog
          open
          onOpenChange={(open) => { if (!open) setCopyTaskInitialValues(null) }}
          initialValues={copyTaskInitialValues}
          entry="task"
          lookbackOnly={copyTaskInitialValues.isLookback === true}
        />
      )}
      {rescheduleTask && (
        <TaskFormDialog
          open
          onOpenChange={(open) => { if (!open) setRescheduleTask(null) }}
          entry="retry"
          initialValues={{ channelId: rescheduleTask.channelId, taskName: rescheduleTask.displayName }}
        />
      )}
      <Dialog open={timeEditor !== null} onOpenChange={(open) => !open && closeTaskEditor(timeEditor)}>
        <DialogContent className="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-[460px]">
          <DialogHeader>
            <DialogTitle>编辑待启动任务</DialogTitle>
            <DialogDescription>
              {timeEditor?.original.autoRecRuleId != null
                ? '仅在手动修改开始或结束时间后，任务才停止跟随节目表；单独改名不会影响跟随。'
                : '可修改任务名称、开始时间和结束时间。'}
              {' '}如果任务在保存前开始录制，本次编辑会被拒绝。
            </DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <div className="space-y-1">
              <label htmlFor="task-edit-name" className="text-sm font-medium">任务名称</label>
              <Input
                id="task-edit-name"
                value={timeEditor?.displayName ?? ''}
                onChange={(event) => updateEditorDraft(timeEditor, { displayName: event.target.value })}
                autoFocus
              />
            </div>
            <div className="space-y-1">
              <div className="text-sm font-medium">开始时间</div>
              <DateTimePicker date={timeEditor?.startTime} setDate={(startTime) => updateEditorDraft(timeEditor, { startTime })} />
            </div>
            <div className="space-y-1">
              <div className="text-sm font-medium">结束时间</div>
              <DateTimePicker date={timeEditor?.endTime} setDate={(endTime) => updateEditorDraft(timeEditor, { endTime })} />
            </div>
            {timeEditor && <ConflictWarning request={editPreview(timeEditor)} />}
            {timeEditor?.saveError && <p role="alert" className="text-sm text-destructive">{timeEditor.saveError}</p>}
            <DialogFooter className="gap-2 sm:gap-0">
              <Button type="button" variant="outline" onClick={() => closeTaskEditor(timeEditor)}>
                取消
              </Button>
              <Button type="button" onClick={() => void onSaveTaskEdit(timeEditor)} disabled={timeEditor?.saving}>
                {timeEditor?.saving ? '保存中…' : '保存'}
              </Button>
            </DialogFooter>
          </div>
        </DialogContent>
      </Dialog>

      <TsCheckDialog
        task={tsDialogTask}
        onOpenChange={(open) => {
          if (!open) {
            setTsDialogTaskId(null)
          }
        }}
      />

      <Dialog open={endEditor !== null} onOpenChange={(open) => !open && closeTaskEditor(endEditor)}>
        <DialogContent className="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-[420px]">
          <DialogHeader>
            <DialogTitle>修改结束时间</DialogTitle>
            <DialogDescription>
              {endEditTask?.isHls && !endEditTask.isLive
                ? 'HLS 回放任务会按新的结束时间重建播放地址；开始录制后不能再修改。'
                : fixedRtspEnd
                  ? '该 RTSP 回放任务录制中只能缩短结束时间，不能延长。'
                  : '录制中延长会继续写入当前文件，缩短会按新时间停止。'}
            </DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <div className="text-sm text-muted-foreground">
              原结束时间：
              {endEditor ? formatDateTime(new Date(endEditor.original.endTime)) : '--'}
            </div>
            <div className="space-y-2">
              <div className="text-xs text-muted-foreground">快捷延长</div>
              <div className="flex flex-wrap gap-2">
                {[5, 10, 30, 60].map((minutes) => (
                  <Button
                    key={minutes}
                    type="button"
                    variant="outline"
                    size="sm"
                    disabled={endEditor?.saving || fixedRtspEnd}
                    onClick={() => addEndTimeMinutes(minutes)}
                  >
                    +{minutes < 60 ? `${minutes} 分钟` : `${minutes / 60} 小时`}
                  </Button>
                ))}
              </div>
            </div>
            <DateTimePicker date={endEditor?.endTime} setDate={(endTime) => updateEditorDraft(endEditor, { endTime })} />
            {endEditor && <ConflictWarning request={editPreview(endEditor)} />}
            {endEditor?.saveError && <p role="alert" className="text-sm text-destructive">{endEditor.saveError}</p>}
            <DialogFooter className="gap-2 sm:gap-0">
              <Button type="button" variant="outline" onClick={() => closeTaskEditor(endEditor)}>取消</Button>
              <Button type="button" onClick={() => void onSaveTaskEdit(endEditor)} disabled={endEditor?.saving}>
                {endEditor?.saving ? '保存中…' : '保存'}
              </Button>
            </DialogFooter>
          </div>
        </DialogContent>
      </Dialog>

      <Dialog open={Boolean(infoModal)} onOpenChange={(open) => { if (!open) closeDetails() }}>
        <DialogContent className="max-h-[85dvh] max-w-[calc(100vw-2rem)] flex flex-col sm:max-w-3xl">
            <DialogHeader>
                <DialogTitle>{infoModal?.title}</DialogTitle>
            </DialogHeader>
            <div className="flex-1 overflow-auto overflow-x-auto bg-muted/50 p-4 rounded-md font-mono text-xs">
                {infoLoading ? (
                    <div className="flex items-center justify-center h-40">
                        <Loader2 className="h-8 w-8 animate-spin text-muted-foreground" />
                    </div>
                ) : (
                    <pre className={infoModal?.wrap ? 'whitespace-pre-wrap break-words' : 'whitespace-pre'}>{infoModal?.content}</pre>
                )}
            </div>
            <DialogFooter className="gap-2 sm:gap-0">
                <Button type="button" variant="outline" onClick={closeDetails}>
                    关闭
                </Button>
                <Button
                    type="button"
                    onClick={() => {
                        if (infoTaskId) {
                            void onViewLog(infoTaskId, infoModal?.title || `Task ${infoTaskId}`)
                        }
                    }}
                    disabled={infoLoading || infoTaskId === null}
                >
                    <FileText className="mr-2 h-4 w-4" />
                    查看录制日志
                </Button>
            </DialogFooter>
        </DialogContent>
      </Dialog>

      <Dialog open={Boolean(logModal)} onOpenChange={(open) => { if (!open) closeDetails() }}>
        <DialogContent className="max-h-[85dvh] max-w-[calc(100vw-2rem)] flex flex-col sm:max-w-3xl">
            <DialogHeader>
                <DialogTitle>{logModal?.title}</DialogTitle>
                {logModal?.truncated && (
                    <DialogDescription>日志较大，仅显示最后部分内容。</DialogDescription>
                )}
            </DialogHeader>
            <div className="flex-1 overflow-auto overflow-x-auto bg-muted/50 p-4 rounded-md font-mono text-xs">
                {logLoading ? (
                    <div className="flex items-center justify-center h-40">
                        <Loader2 className="h-8 w-8 animate-spin text-muted-foreground" />
                    </div>
                ) : (
                    <pre className="whitespace-pre-wrap [overflow-wrap:anywhere] lg:whitespace-pre lg:[overflow-wrap:normal]">{logModal?.content || '暂无日志内容'}</pre>
                )}
            </div>
            <DialogFooter>
                <Button type="button" variant="outline" onClick={closeDetails}>
                    关闭
                </Button>
            </DialogFooter>
        </DialogContent>
      </Dialog>
    </div>
  )
}

export default TasksPage
