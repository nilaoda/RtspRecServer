import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { Loader2, Plus, EllipsisVertical, Copy, Info, Download, Trash2, StopCircle, Ban, RefreshCw, CalendarClock, ChevronLeft, ChevronRight, FileText, FolderSearch, Pencil, GanttChart, List, X, Search, SlidersHorizontal, Check, CircleHelp, TriangleAlert, CircleAlert } from 'lucide-react'
import { toast } from 'sonner'

import { useAppContext } from '../../app/context'
import { useNow, useNowGetter } from '../shared/now-context'
import { extendLiveTasks, getTaskLog, retryTask, updateTasksEndTime } from '../../services/api'
import type { ChannelConfig, RecordingTaskDto, RecordingTaskRuntimeSnapshot } from '../../types'
import { formatDateTime, formatDuration, toLocalIsoString } from '../shared/format'
import {
  activeRetriesByRoot, getRecordedDurationMs, getRecordingBitrateKbps, isAutoRetry, normalizeStatus, pendingLabel, retryRootId,
  type RecordingStatusKey,
} from '../shared/recording-task'
import { CancelTaskDialog, TaskRetryInfo } from '../shared/TaskRetry'
import { useRecordingRuntime } from '../shared/useRecordingRuntime'
import { ConflictWarning } from '../shared/ConflictWarning'
import { ChannelProtocolBadge, getChannelProtocol } from '@/components/channel-protocol-badge'
import ChannelLogo from '../shared/ChannelLogo'
import TaskDetailsSheet from './TaskDetailsSheet'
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
import { compareTaskTimes, getTaskFormInitialValues, type TaskFormInitialValues } from './task-form-values'
import { canLocateRecording, canUseRecording } from './task-actions.ts'
import { historyQuery, matchesActiveTask, rangeLabels, sourceLabels, statusLabel, tabStatuses, taskFilterChips, taskFilters } from './task-filters'
import { formatBitrateKbps, formatPlannedDuration, formatTaskBytes, taskTimeDisplay } from './task-display'
import { useTaskPage } from './useTaskPage'
import TsCheckDialog from './TsCheckDialog'
import PlayLinkMenu from '../shared/play-link-menu'
import { receptionNotice, tsCodecText, tsTrackText, tsVerdictLabel } from './ts-display'

import { cn } from "@/lib/utils"
import { Button } from "@/components/ui/button"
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
import { DateTimePicker } from "@/components/ui/date-time-picker"
import { Progress } from "@/components/ui/progress"
import { Input } from "@/components/ui/input"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuLabel, DropdownMenuSeparator, DropdownMenuTrigger } from '@/components/ui/dropdown-menu'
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

type TaskTab = 'active' | 'completed'

const PAGE_SIZE = 20

const taskColumns: readonly TableColumnWidth[] = [
  { id: 'selection', width: 38 },
  { id: 'id', label: 'ID', hideable: true, defaultHidden: true, width: 48 },
  { id: 'displayName', label: '任务名称', width: 223, autoMin: 140, grow: true, resize: { min: 88, max: 4096 } },
  { id: 'channel', label: '频道', hideable: true, collapsePriority: 3, width: 184, autoMin: 156, grow: true, resize: { min: 140, max: 480 } },
  { id: 'status', label: '状态', width: 109 },
  { id: 'time', label: '录制时间', hideable: true, width: 152, autoMin: 142, resize: { min: 128, max: 320 } },
  { id: 'duration', label: '时长 / 进度', hideable: true, width: 169, autoMin: 158, resize: { min: 146, max: 320 } },
  { id: 'size', label: '写入速率 / 大小', hideable: true, collapsePriority: 2, width: 120, autoMin: 110, resize: { min: 104, max: 300 } },
  { id: 'tsCheck', label: 'TS 检测', hideable: true, collapsePriority: 1, width: 129, autoMin: 114, resize: { min: 104, max: 480 } },
  { id: 'actions', width: 80 },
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
  ratePending: boolean
  isFinished: boolean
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

  const bitrateKbps = getRecordingBitrateKbps(task, Number.isFinite(finishedAt) ? finishedAt : nowMs)
  const ratePending = normalizedStatus === 'Recording' && task.isHls && task.isLive && bitrateKbps <= 0
  const bitrateDisplay = ratePending ? '测量中' : formatBitrateKbps(bitrateKbps)

  return {
    normalizedStatus,
    start,
    displayStart,
    startedAt,
    plannedDuration,
    recordedDuration,
    progress,
    bitrateDisplay,
    ratePending,
    isFinished: tabStatuses.completed.includes(normalizedStatus),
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

const TaskChannelIdentity = ({
  channelId,
  channelName,
  channel,
  className,
}: {
  channelId: number
  channelName: string
  channel?: ChannelConfig
  className?: string
}) => (
  <div className={cn('flex min-w-0 items-center gap-2.5', className)}>
    <ChannelLogo name={channelName} className="h-8 w-14 shrink-0" fallbackClassName="text-sm" />
    <div className="flex min-w-0 flex-1 flex-col items-start gap-0.5">
      <div className="flex h-6 w-full min-w-0 items-center">
        <span className="truncate text-[13px] text-foreground/85">{channelId} - {channelName}</span>
      </div>
      <div className="flex h-4 items-center">
        {channel && <ChannelProtocolBadge url={channel.url} />}
      </div>
    </div>
  </div>
)

const TaskStatusIndicator = ({ status, skipped }: { status: RecordingStatusKey; skipped?: boolean }) => {
  const label = skipped ? '已跳过' : statusLabel[status]
  const dot = skipped
    ? 'bg-muted-foreground/50'
    : status === 'Recording'
      ? 'bg-success'
      : status === 'Completed'
        ? 'bg-success'
        : status === 'Failed'
          ? 'bg-destructive'
          : status === 'Stopped'
            ? 'bg-warning'
            : 'bg-muted-foreground/55'
  const tone = skipped
    ? 'text-muted-foreground'
    : status === 'Recording'
      ? 'font-medium text-primary'
      : status === 'Completed'
        ? 'text-success'
        : status === 'Failed'
          ? 'font-medium text-destructive'
          : status === 'Stopped'
            ? 'text-warning'
            : 'text-muted-foreground'
  return (
    <span className={cn('inline-flex items-center gap-1.5 whitespace-nowrap text-[13px] leading-5', tone)}>
      <span className={cn('h-1.5 w-1.5 shrink-0 rounded-full', dot)} aria-hidden="true" />
      {label}
    </span>
  )
}

const TaskStatusDetail = ({ task, status, runtime, onViewFailure }: {
  task: RecordingTaskDto
  status: RecordingStatusKey
  runtime: RecordingTaskRuntimeSnapshot | null
  onViewFailure: (task: RecordingTaskDto) => void
}) => {
  const now = useNow()
  if (status === 'Failed' && task.errorMessage) {
    return (
      <button
        type="button"
        className="mt-0.5 block max-w-full truncate text-left text-xs text-destructive hover:underline"
        onClick={() => onViewFailure(task)}
      >
        失败详情
      </button>
    )
  }

  const reason = runtime?.pendingReasons[task.id]
  const sharedCount = runtime?.sharedTaskCounts[task.id] ?? 0
  const detail = status === 'Pending' ? pendingLabel(task, reason, now.getTime())
    : status === 'Recording' && sharedCount > 1 ? `共享收流 · ${sharedCount} 个任务` : null
  return detail && (
    <div className="mt-0.5 max-w-full truncate text-xs leading-4 text-muted-foreground" title={detail}>
      {detail}
    </div>
  )
}

const TaskProgress = ({
  recordedDuration,
  plannedDuration,
  progress,
  status,
  pending = false,
}: {
  recordedDuration: number | null
  plannedDuration: number
  progress: number
  status: RecordingStatusKey
  pending?: boolean
}) => {
  if (pending) {
    return <span className="text-xs text-muted-foreground">计划 {formatPlannedDuration(plannedDuration)}</span>
  }
  return (
    <div className="w-full space-y-1.5">
      <div className="flex flex-wrap items-baseline gap-x-1.5 whitespace-nowrap font-mono text-[13px] leading-5 tabular-nums">
        <span className="font-medium text-foreground">
          {recordedDuration == null ? '--:--:--' : formatDuration(recordedDuration)}
        </span>
        <span className="text-xs text-muted-foreground">
          / {plannedDuration > 0 ? formatDuration(plannedDuration) : '--:--:--'}
        </span>
      </div>
      <Progress
        value={progress}
        className="h-1"
        indicatorClassName={cn(
          status === 'Failed'
            ? 'bg-destructive'
            : status === 'Stopped'
              ? 'bg-warning'
              : 'bg-success',
        )}
      />
    </div>
  )
}

const TsVerdictCell = ({ task, status, onOpen, className }: {
  task: RecordingTaskDto
  status: RecordingStatusKey
  onOpen: () => void
  className?: string
}) => {
  if (!task.tsCheck) {
    if (status === 'Recording') {
      return (
        <button
          type="button"
          aria-haspopup="dialog"
          aria-label="TS 检测详情：检测中"
          onClick={onOpen}
          className={cn('inline-flex items-center gap-1.5 whitespace-nowrap rounded-sm text-xs text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring', className)}
        >
          <Loader2 className="h-3 w-3 animate-spin" aria-hidden="true" />
          检测中
        </button>
      )
    }
    return <span className={cn('text-xs text-muted-foreground', className)}>—</span>
  }

  const verdict = task.tsCheck.verdict
  const notice = receptionNotice(task.tsCheck)
  const warning = verdict === 'warning' || (verdict === 'pass' && notice !== null)
  const error = verdict === 'error'
  const label = verdict === 'pass'
    ? notice ?? '正常'
    : warning
      ? (task.tsCheck.warningCount > 0 ? `${task.tsCheck.warningCount} 警告` : '警告')
      : error
        ? (task.tsCheck.errorCount > 0 ? `${task.tsCheck.errorCount} 异常` : '异常')
        : tsVerdictLabel[verdict] ?? '未知'
  const Icon = error ? CircleAlert : warning ? TriangleAlert : verdict === 'pass' ? Check : CircleHelp
  const tone = error
    ? 'font-medium text-destructive'
    : warning
      ? 'font-medium text-warning'
      : 'text-muted-foreground'

  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <button
          type="button"
          aria-haspopup="dialog"
          aria-label={`TS 检测详情：${label}，错误 ${task.tsCheck.errorCount}，警告 ${task.tsCheck.warningCount}`}
          onClick={onOpen}
          className={cn(
            'inline-flex max-w-full items-center gap-1.5 whitespace-nowrap rounded-sm text-xs leading-5 outline-none transition-colors hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring/50',
            tone,
            className,
          )}
        >
          <Icon className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          <span className="truncate">{label}</span>
        </button>
      </TooltipTrigger>
      <TooltipContent side="top" align="start" className="max-w-[260px] space-y-1 text-xs">
        <div className="font-medium">
          TS 检测：{tsVerdictLabel[verdict] ?? '未知'} · 错误 {task.tsCheck.errorCount} · 警告 {task.tsCheck.warningCount}
        </div>
        {notice && <div>{notice} · 查看接收统计</div>}
        <div>视频：{tsTrackText(task.tsCheck.videoTracks, task.tsCheck.video)} · 音频：{tsTrackText(task.tsCheck.audioTracks, task.tsCheck.audio)}</div>
        <div>码率 {task.tsCheck.bitrateKbps.toFixed(0)} kbps</div>
        <div className="text-muted-foreground">点击查看完整扫描结果</div>
      </TooltipContent>
    </Tooltip>
  )
}

const ALL_FILTER_VALUE = '__all__'

const FilterSelect = ({ label, value, onChange, className, options }: {
  label: string
  value: string
  onChange: (value: string) => void
  className?: string
  options: readonly { value: string; label: string }[]
}) => (
  <div className={cn('min-w-0 flex-1 sm:flex-none', className)}>
    <Select
      value={value || ALL_FILTER_VALUE}
      onValueChange={next => onChange(next === ALL_FILTER_VALUE ? '' : next)}
    >
      <SelectTrigger aria-label={label} className="h-9 w-full">
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        {options.map(option => (
          <SelectItem key={option.value || ALL_FILTER_VALUE} value={option.value || ALL_FILTER_VALUE}>
            {option.label}
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  </div>
)

const TasksPage = () => {
  const layout = useTableLayout('tasks', taskColumns, true)
  const { tasks, historyTotal, taskRevision, channels, autoRecRules, reloadTasks, stopTask, stopTasks, updateTaskEndTime, updateTaskTime, followAutoRecTask, deleteTask, deleteTasks, getTaskMediaInfo, totalBitrateKbps } = useAppContext()
  const now = useNow()
  const getNow = useNowGetter()
  const location = useLocation()
  const navigate = useNavigate()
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
  const [searchDraft, setSearchDraft] = useState(filters.query)
  const composingSearch = useRef(false)
  const requestedPage = Number(searchParams.get('page'))
  const page = Number.isInteger(requestedPage) && requestedPage > 0 ? Math.min(requestedPage, 2147483647) : 1
  const isHistory = linkedTaskId === null && filters.tab === 'completed'
  const query = useMemo(() => isHistory ? historyQuery(filters, page, PAGE_SIZE) : null, [isHistory, filters, page])
  const remote = useTaskPage(query, linkedActive ? null : linkedTaskId, taskRevision)
  const linkedTask = linkedTaskId !== null ? linkedActive ?? remote?.items[0] : undefined
  const activeTab = linkedTask ? getTaskTab(normalizeStatus(linkedTask.status)) : filters.tab
  const chips = taskFilterChips(filters)
  const filterCount = chips.length
  const hasFilters = chips.length > 0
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
  useEffect(() => {
    if (!composingSearch.current) setSearchDraft(filters.query)
  }, [filters.query])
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
  const clearFilters = () => {
    const next = new URLSearchParams(searchParams)
    for (const key of ['q', 'source', 'status', 'range', 'start', 'end', 'page']) next.delete(key)
    setSearchParams(next, { replace: true })
  }
  const setPage = (value: number) => updateFilter('page', String(value))
  const resetFilters = (tab: string) => setSearchParams(tab === 'completed' ? { tab } : {})
  const [selectedTaskIds, setSelectedTaskIds] = useState<Set<number>>(() => new Set())
  const [bulkStopConfirmOpen, setBulkStopConfirmOpen] = useState(false)
  const [bulkDeleteConfirmOpen, setBulkDeleteConfirmOpen] = useState(false)
  const [bulkEndTimeEditor, setBulkEndTimeEditor] = useState<{
    taskIds: number[]
    skippedCount: number
    endTime: Date | undefined
    saving: boolean
    error?: string
  } | null>(null)
  const [extending, setExtending] = useState(false)

  const taskCounts = { active: tasks.length, completed: historyTotal }
  const showIdColumn = layout.visibleColumns.some(column => column.id === 'id')
  const recordingCount = tasks.filter(task => normalizeStatus(task.status) === 'Recording').length
  const totalRateLabel = totalBitrateKbps > 0
    ? formatBitrateKbps(totalBitrateKbps)
    : recordingCount > 0 ? '测量中' : '无录制任务'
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

  // 不修改列表 URL；重试跳转或浏览器返回时，不把抽屉带到新的查询页。
  const [drawer, setDrawer] = useState<{ id: number; params: URLSearchParams } | null>(null)
  const drawerTaskId = drawer?.params === searchParams ? drawer.id : null
  const setDrawerTaskId = (id: number | null) => setDrawer(id === null ? null : { id, params: searchParams })
  const drawerTrigger = useRef<HTMLButtonElement>(null)

  // 优先使用实时任务和当前页，移出活动列表后再按 ID 读取终态或删除结果。深链已有单条查询。
  const listedTask = drawerTaskId === null ? undefined
    : tasks.find(task => task.id === drawerTaskId) ?? visibleTasks.find(task => task.id === drawerTaskId)
  const isLinkedDetail = drawerTaskId !== null && String(drawerTaskId) === linkedTaskId
  const missingId = drawerTaskId !== null && !listedTask && !isLinkedDetail ? String(drawerTaskId) : null
  const fallback = useTaskPage(null, missingId, taskRevision)
  const drawerPage = isLinkedDetail ? remote : fallback
  const drawerTask = listedTask ?? drawerPage?.items[0]
  const drawerDisplay = drawerTask && getTaskDisplay(drawerTask, now.getTime(), retries)

  const renderTaskName = (task: RecordingTaskDto) => {
    const name = task.displayName || task.taskName || `#${task.id}`
    return (
      <button type="button" aria-haspopup="dialog" title={name}
        className="block min-w-0 max-w-full truncate rounded-sm text-left text-[14px] font-semibold leading-5 text-foreground underline-offset-4 transition-colors hover:text-primary hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/40"
        onClick={event => {
          drawerTrigger.current = event.currentTarget
          setDrawerTaskId(task.id)
        }}>
        {name}
      </button>
    )
  }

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
  const selectedEndEditableTasks = useMemo(
    () => selectedTasks.filter((task) =>
      canEditTaskEndTime(normalizeStatus(task.status), task.isHls, task.isLive)),
    [selectedTasks],
  )
  const bulkEndTimeTasks = useMemo(
    () => bulkEndTimeEditor
      ? tasks.filter((task) => bulkEndTimeEditor.taskIds.includes(task.id))
      : [],
    [bulkEndTimeEditor, tasks],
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
    setBulkEndTimeEditor(null)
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

  const openBulkEndTimeEditor = useCallback(() => {
    if (selectedEndEditableTasks.length === 0) return
    const latestEnd = selectedEndEditableTasks.reduce((latest, task) => {
      const value = parseTaskTime(task.endTime)
      return Number.isFinite(value) ? Math.max(latest, value) : latest
    }, 0)
    const fallback = getNow().getTime() + 60 * 60 * 1000
    setTaskEditor(null)
    setBulkEndTimeEditor({
      taskIds: selectedEndEditableTasks.map((task) => task.id),
      skippedCount: selectedTasks.length - selectedEndEditableTasks.length,
      endTime: new Date(latestEnd > 0 ? latestEnd : fallback),
      saving: false,
    })
  }, [getNow, selectedEndEditableTasks, selectedTasks.length])

  const updateBulkEndTimeDraft = (patch: Partial<Pick<NonNullable<typeof bulkEndTimeEditor>, 'endTime'>>) => {
    setBulkEndTimeEditor((current) => current ? { ...current, ...patch, error: undefined } : current)
  }

  const addBulkEndTimeMinutes = (minutes: number) => {
    const now = getNow()
    setBulkEndTimeEditor((current) => {
      if (!current) return current
      const base = current.endTime && current.endTime.getTime() > now.getTime() ? current.endTime : now
      return { ...current, endTime: new Date(base.getTime() + minutes * 60 * 1000), error: undefined }
    })
  }

  const onSaveBulkEndTime = async () => {
    const editor = bulkEndTimeEditor
    if (!editor || editor.saving) return
    if (!editor.endTime) {
      setBulkEndTimeEditor((current) => current ? { ...current, error: '请选择结束时间' } : current)
      return
    }
    const endTime = toLocalIsoString(editor.endTime)
    const currentTasks = tasks.filter((task) => editor.taskIds.includes(task.id))
    const nowIso = toLocalIsoString(getNow())
    const validCount = currentTasks.filter((task) => {
      if (compareTaskTimes(endTime, task.startTime) <= 0) return false
      if (requiresFutureTaskEnd(task) && compareTaskTimes(endTime, nowIso) <= 0) return false
      if (normalizeStatus(task.status) === 'Recording' && !task.isLive && !task.isHls &&
          task.canExtendRtspPlayback === false && compareTaskTimes(endTime, task.endTime) > 0) return false
      return true
    }).length
    if (validCount === 0) {
      setBulkEndTimeEditor((current) => current ? {
        ...current,
        error: '结束时间必须晚于任务开始时间及当前时间，并符合录制中的修改限制',
      } : current)
      return
    }
    setBulkEndTimeEditor((current) => current ? { ...current, saving: true, error: undefined } : current)
    try {
      const result = await updateTasksEndTime(editor.taskIds, endTime)
      await reloadTasks()
      if (result.failed === 0) {
        toast.success(`已修改 ${result.succeeded} 个任务的结束时间`)
        setBulkEndTimeEditor(null)
      } else if (result.succeeded === 0) {
        setBulkEndTimeEditor((current) => current ? {
          ...current,
          saving: false,
          error: '所选任务均无法修改结束时间，可能已结束或状态已变化',
        } : current)
        toast.error('批量修改结束时间失败')
      } else {
        toast.warning(`已修改 ${result.succeeded} 个任务，${result.failed} 个任务无法修改`)
        setBulkEndTimeEditor(null)
      }
    } catch {
      setBulkEndTimeEditor((current) => current ? { ...current, saving: false, error: '保存失败，请重试' } : current)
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

  const renderActions = (task: RecordingTaskDto, display: TaskDisplay) => {
    const { normalizedStatus, isFinished, canEditEndTime, canEditTaskTime, canFollowAutoRec, canRetry } = display
    const hasRecording = canUseRecording(task)
    const title = task.displayName || task.taskName || `#${task.id}`
    const actionButton = 'h-8 w-8 rounded-md text-muted-foreground hover:bg-muted hover:text-foreground lg:h-7 lg:w-6'
    return (
      <div className="flex shrink-0 items-center justify-end gap-0">
        {canEditTaskTime && (
          <Button variant="ghost" size="icon" className={actionButton} onClick={() => openTaskTimeEditor(task)}
            aria-label="编辑待启动任务" title="编辑时间和任务名称">
            <Pencil className="h-[15px] w-[15px]" />
          </Button>
        )}
        {normalizedStatus === 'Recording' && canEditEndTime && (
          <Button variant="ghost" size="icon" className={actionButton} onClick={() => openEndTimeEditor(task)}
            aria-label="修改结束时间" title="修改结束时间">
            <CalendarClock className="h-[15px] w-[15px]" />
          </Button>
        )}
        {canRetry && (
          <Button variant="ghost" size="icon" className={actionButton} onClick={() => openRetry(task)}
            aria-label="重试任务" title="重试任务">
            <RefreshCw className="h-[15px] w-[15px]" />
          </Button>
        )}
        {hasRecording && (
          <PlayLinkMenu
            path={getTaskPlayPath(task)}
            name={getTaskDownloadFileName(task)}
            className={actionButton}
            recordingInfo={{
              fileName: getTaskDownloadFileName(task),
              fileSizeBytes: task.bytesWritten,
              durationSeconds: task.pcrElapsedSeconds ?? null,
            }}
          />
        )}
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <Button variant="ghost" size="icon" className={actionButton} aria-label={`任务 #${task.id} 更多操作`} title="更多操作">
              <EllipsisVertical className="h-[15px] w-[15px]" />
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" className="max-w-[min(85vw,20rem)]">
            <DropdownMenuLabel className="break-words">#{task.id} · {title}</DropdownMenuLabel>
            {normalizedStatus === 'Pending' && canEditEndTime && (
              <DropdownMenuItem onSelect={() => openEndTimeEditor(task)}><CalendarClock />修改结束时间</DropdownMenuItem>
            )}
            {canFollowAutoRec && (
              <DropdownMenuItem onSelect={() => void onFollowAutoRec(task)}><RefreshCw />恢复跟随节目表</DropdownMenuItem>
            )}
            {hasRecording && (
              <>
                <DropdownMenuItem asChild>
                  <a href={getTaskDownloadUrl(task)} target="_blank" rel="noreferrer"><Download />下载文件</a>
                </DropdownMenuItem>
                <DropdownMenuItem onSelect={() => void onViewInfo(task.id, title)}><Info />查看媒体信息</DropdownMenuItem>
              </>
            )}
            {canLocateRecording(task) && (
              <DropdownMenuItem asChild>
                <Link to={`/recordings?taskId=${task.id}`} state={{ fromTasks: true }}><FolderSearch />定位录像</Link>
              </DropdownMenuItem>
            )}
            {task.filePath?.trim() && !task.isSkipped && (
              <DropdownMenuItem onSelect={() => void onViewLog(task.id, title)}><FileText />查看录制日志</DropdownMenuItem>
            )}
            {normalizedStatus === 'Completed' && !task.isSkipped && (
              <DropdownMenuItem onSelect={() => openTaskCopy(task)}><Copy />使用相同参数新建任务</DropdownMenuItem>
            )}
            <DropdownMenuSeparator />
            {normalizedStatus === 'Pending' && (
              <DropdownMenuItem className="text-destructive focus:text-destructive" onSelect={() => setCancelTarget(task)}>
                <Ban />{isAutoRetry(task) ? '取消自动重试' : '取消任务'}
              </DropdownMenuItem>
            )}
            {normalizedStatus === 'Recording' && (
              <DropdownMenuItem className="text-destructive focus:text-destructive"
                onSelect={() => setStopConfirmOpen({ isOpen: true, taskId: task.id })}>
                <StopCircle />停止任务
              </DropdownMenuItem>
            )}
            {isFinished && (
              <DropdownMenuItem className="text-destructive focus:text-destructive"
                onSelect={() => setDeleteConfirmOpen({ isOpen: true, taskId: task.id })}>
                <Trash2 />删除记录
              </DropdownMenuItem>
            )}
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    )
  }

  // 桌面表格和移动卡片共用同一份派生数据，避免每秒重复查找频道、规则和格式化时间。
  const rows = showTimeline ? [] : pagedTasks.map(task => {
    const display = getTaskDisplay(task, now.getTime(), retries)
    const { start, displayStart, startedAt } = display
    const channel = channels.find(item => item.id === task.channelId)
    const rule = task.autoRecRuleId == null ? null : autoRecRules.find(item => item.id === task.autoRecRuleId)
    const kindLabel = task.isLookback ? '回看' : task.isLive ? '直播' : '回放'
    const sourceSummary = task.autoRecRuleId != null
      ? `自动录制${rule?.name ? ` · ${rule.name}` : ''}${task.autoRecOverride ? ' · 已手动调整' : ''}`
      : task.timerId != null ? '定时录制' : '手动录制'
    const secondary = `${kindLabel} · ${sourceSummary}`
    const channelTitle = `频道 #${task.channelId} · ${task.channelName}${channel ? ` · ${getChannelProtocol(channel.url).label}` : ''}`
    const end = parseTaskTime(task.endTime)
    const startText = formatDateTime(new Date(displayStart))
    const endText = formatDateTime(new Date(end))
    const timeTitle = task.isLive && displayStart !== start
      ? `${Number.isFinite(startedAt) ? '实际' : '预计'}开始 ${startText}；预约开始 ${formatDateTime(new Date(start))}；结束 ${endText}`
      : `${startText} – ${endText}`
    return {
      task, display, channel, kindLabel, sourceSummary, secondary, channelTitle, timeTitle,
      selected: selectedTaskIds.has(task.id),
      timeDisplay: taskTimeDisplay(displayStart, end, now.getTime()),
    }
  })

  return (
    <TooltipProvider delayDuration={250}>
      <div className="min-w-0 pb-16 lg:flex lg:h-full lg:min-h-0 lg:flex-col lg:pb-0">
        <div className="flex shrink-0 flex-wrap items-center gap-x-2 gap-y-2 sm:gap-x-3">
          <h1 className="order-1 text-[24px] font-bold leading-tight tracking-tight text-foreground sm:text-[26px]">任务管理</h1>
          <div className="order-3 flex basis-full flex-wrap items-center gap-x-2 gap-y-1 text-[13px] sm:order-2 sm:basis-auto">
            <span className={cn(
              'inline-flex items-center gap-1.5 font-medium',
              recordingCount > 0 ? 'text-primary' : 'text-muted-foreground',
            )}>
              <span
                className={cn('h-1.5 w-1.5 rounded-full', recordingCount > 0 ? 'bg-success' : 'bg-muted-foreground/50')}
                aria-hidden="true"
              />
              {recordingCount} 项录制中
            </span>
            <span className="text-muted-foreground/45" aria-hidden="true">·</span>
            <span className="text-muted-foreground">
              总写入{' '}
              <span className={cn(
                'tabular-nums',
                totalBitrateKbps > 0 ? 'font-semibold text-foreground' : 'font-normal text-muted-foreground',
              )}>
                {totalRateLabel}
              </span>
            </span>
          </div>
          <div className="order-2 ml-auto flex shrink-0 items-center gap-2 sm:order-3">
            {linkedTaskId === null && (
              <>
                <Button
                  type="button"
                  variant={filterCount ? 'secondary' : 'outline'}
                  size="sm"
                  className="h-9 px-2.5 text-[13px]"
                  aria-expanded={showFilters}
                  aria-label="筛选任务"
                  onClick={() => setShowFilters((value) => !value)}
                >
                  <SlidersHorizontal className="h-3.5 w-3.5" />
                  <span className="hidden sm:inline">筛选{filterCount > 0 ? ` (${filterCount})` : ''}</span>
                  {filterCount > 0 && <span className="text-[11px] tabular-nums sm:hidden">{filterCount}</span>}
                </Button>
                {!showTimeline && <TableLayoutMenu layout={layout} />}
              </>
            )}
            <Button onClick={() => setCreateOpen(true)} className="h-9 shrink-0 px-3 sm:px-3.5">
              <Plus className="h-4 w-4" />
              <span className="hidden sm:inline">新建录制任务</span>
              <span className="sm:hidden">新建</span>
            </Button>
          </div>
        </div>

        <Tabs value={activeTab} onValueChange={resetFilters} className="mt-4 lg:flex lg:min-h-0 lg:flex-1 lg:flex-col">
          <div className="flex shrink-0 flex-wrap items-end justify-between gap-x-2 gap-y-2 border-b border-border sm:gap-x-3">
            <TabsList className="h-auto gap-4 rounded-none bg-transparent p-0 text-muted-foreground sm:gap-6">
              {(Object.keys(taskTabs) as TaskTab[]).map((tab) => (
                <TabsTrigger
                  key={tab}
                  value={tab}
                  className="relative h-9 gap-2 rounded-none border-0 bg-transparent px-0 pb-2.5 pt-1 text-[13px] font-medium shadow-none transition-colors hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring/40 data-[state=active]:bg-transparent data-[state=active]:text-primary data-[state=active]:shadow-none"
                >
                  {taskTabs[tab].label}
                  <span className={cn(
                    'min-w-5 rounded-md px-1.5 py-0.5 text-center font-mono text-[10px] leading-4 tabular-nums',
                    activeTab === tab ? 'bg-secondary text-primary' : 'bg-muted text-muted-foreground',
                  )}>
                    {taskCounts[tab]}
                  </span>
                  {activeTab === tab && (
                    <span className="absolute inset-x-0 -bottom-px h-0.5 rounded-full bg-primary" aria-hidden="true" />
                  )}
                </TabsTrigger>
              ))}
            </TabsList>
            <div
              className={cn(
                'mb-2 ml-auto flex items-center rounded-lg border border-border bg-surface p-0.5',
                activeTab !== 'active' && 'invisible',
              )}
              role="group"
              aria-label="视图切换"
              aria-hidden={activeTab !== 'active'}
              inert={activeTab !== 'active'}
            >
              <button
                type="button"
                aria-pressed={!showTimeline}
                onClick={() => { if (showTimeline) toggleView() }}
                className={cn(
                  'inline-flex h-7 items-center gap-1 rounded-md px-1.5 text-xs outline-none transition-colors focus-visible:ring-2 focus-visible:ring-ring/40 sm:gap-1.5 sm:px-2.5',
                  !showTimeline ? 'bg-background font-medium text-foreground shadow-sm' : 'text-muted-foreground hover:text-foreground',
                )}
              >
                <List className="h-3.5 w-3.5" aria-hidden="true" />
                列表
              </button>
              <button
                type="button"
                aria-pressed={showTimeline}
                onClick={() => { if (!showTimeline) toggleView() }}
                className={cn(
                  'inline-flex h-7 items-center gap-1 rounded-md px-1.5 text-xs outline-none transition-colors focus-visible:ring-2 focus-visible:ring-ring/40 sm:gap-1.5 sm:px-2.5',
                  showTimeline ? 'bg-background font-medium text-foreground shadow-sm' : 'text-muted-foreground hover:text-foreground',
                )}
              >
                <GanttChart className="h-3.5 w-3.5" aria-hidden="true" />
                时间轴
              </button>
            </div>
          </div>

          <TabsContent value={activeTab} className="m-0 lg:flex lg:min-h-0 lg:flex-1 lg:flex-col">
            {linkedTaskId === null && showFilters && (
              <div className="mt-3 flex shrink-0 flex-wrap items-center gap-2">
                <div className="relative min-w-0 flex-1 sm:max-w-[280px]">
                  <Search className="pointer-events-none absolute left-3 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
                  <Input
                    type="search"
                    className="h-9 w-full pl-8"
                    placeholder="搜索任务、频道或 ID"
                    aria-label="搜索任务、频道或 ID"
                    value={searchDraft}
                    onChange={event => {
                      const value = event.target.value
                      setSearchDraft(value)
                      if (!composingSearch.current) updateFilter('q', value)
                    }}
                    onCompositionStart={() => { composingSearch.current = true }}
                    onCompositionEnd={event => {
                      composingSearch.current = false
                      const value = event.currentTarget.value
                      setSearchDraft(value)
                      updateFilter('q', value)
                    }}
                  />
                </div>
                <div className="flex w-full flex-wrap items-center gap-2 lg:w-auto">
                  <FilterSelect
                    label="任务状态"
                    value={filters.status ?? ''}
                    onChange={value => updateFilter('status', value)}
                    className="lg:w-[116px]"
                    options={[
                      { value: '', label: '全部状态' },
                      ...tabStatuses[activeTab].map(status => ({ value: status, label: statusLabel[status] })),
                    ]}
                  />
                  <FilterSelect
                    label="任务来源"
                    value={filters.source ?? ''}
                    onChange={value => updateFilter('source', value)}
                    className="lg:w-[124px]"
                    options={[
                      { value: '', label: '全部来源' },
                      ...Object.entries(sourceLabels).map(([key, label]) => ({ value: key, label })),
                    ]}
                  />
                  {!showTimeline && (
                    <FilterSelect
                      label="任务时间"
                      value={filters.range ?? ''}
                      onChange={value => updateFilter('range', value)}
                      className="lg:w-[124px]"
                      options={[
                        { value: '', label: '全部时间' },
                        ...[activeTab === 'active' ? 'next' : 'recent', 'today', 'yesterday', 'week', 'custom']
                          .map(key => ({ value: key, label: rangeLabels[key] })),
                      ]}
                    />
                  )}
                  {filters.range === 'custom' && (
                    <div className="flex w-full basis-full flex-wrap items-center gap-2 text-xs text-muted-foreground">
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
            {linkedTaskId === null && hasFilters && (
              <div className="mt-3 flex shrink-0 flex-wrap items-center gap-1.5 text-xs" aria-label="已选筛选条件" role="group">
                {chips.map(({ key, label }) => (
                  <button key={key} type="button" title={label} aria-label={`移除筛选：${label}`}
                    className="inline-flex min-h-7 min-w-0 max-w-full items-center gap-1 rounded-md border border-border bg-surface px-2 text-xs text-foreground transition-colors hover:bg-muted"
                    onClick={() => updateFilter(key, '')}>
                    <span className="truncate">{label}</span>
                    <X aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                  </button>
                ))}
                <Button size="sm" variant="ghost" className="h-7 px-2 text-xs text-muted-foreground" onClick={clearFilters}>清除全部</Button>
                {!showTimeline && (
                  <span role="status" className="ml-auto whitespace-nowrap text-xs text-muted-foreground tabular-nums">
                    {loading ? '查询中…' : remote?.error ? '查询失败' : `匹配 ${total} / ${taskCounts[activeTab]} 条`}
                  </span>
                )}
              </div>
            )}
            {linkedTaskId !== null && (
              <div className="mt-3 flex shrink-0 flex-wrap gap-2">
                {location.state?.fromRecordings && (
                  <Button size="sm" variant="outline" className="h-8" onClick={() => navigate(-1)}><ChevronLeft className="h-3.5 w-3.5" />返回录像列表</Button>
                )}
                <Button size="sm" variant="outline" className="h-8" onClick={() => timeline ? updateFilter('task', '') : resetFilters(activeTab)}>
                  {timeline ? '返回时间轴' : '返回全部任务'}
                </Button>
              </div>
            )}
              {showTimeline ? (
                <div className="mt-4 min-h-0 overflow-hidden rounded-lg border border-border bg-card lg:flex-1 lg:overflow-y-auto lg:pb-14">
                  <TaskTimeline tasks={visibleTasks} now={now} runtime={runtime} onDate={date => updateFilter('date', date)} />
                </div>
              ) : (
                <>
                  <div className={cn(
                    'mt-4 flex h-10 shrink-0 flex-nowrap items-center justify-between gap-2 rounded-lg border border-border bg-surface px-3',
                    pagedTasks.length === 0 && 'hidden',
                  )}>
                    <div className="flex min-w-0 items-center gap-3">
                      <label className="flex shrink-0 items-center gap-2 text-xs text-muted-foreground lg:hidden">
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
                      <span className="truncate text-xs text-muted-foreground">
                        {selectedCount > 0
                          ? <>已选 <span className="font-medium text-foreground">{selectedCount}</span> 项</>
                          : '勾选任务后可批量操作'}
                      </span>
                    </div>
                    {selectedCount > 0 && (
                      <div className="ml-auto flex min-w-0 items-center gap-1.5 overflow-x-auto scrollbar-hide">
                        {selectedEndEditableTasks.length > 0 && (
                          <Button
                            type="button"
                            variant="outline"
                            size="sm"
                            className="h-8 shrink-0"
                            onClick={openBulkEndTimeEditor}
                            title="批量修改所选任务的结束时间"
                          >
                            <CalendarClock className="h-3.5 w-3.5" />
                            修改结束时间
                          </Button>
                        )}
                        {selectedLiveRecordingIds.length > 0 && (
                          <DropdownMenu>
                            <DropdownMenuTrigger asChild>
                              <Button type="button" variant="outline" size="sm" className="h-8 shrink-0" disabled={extending}>
                                <CalendarClock className="h-3.5 w-3.5" />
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
                            className="h-8 shrink-0"
                            onClick={() => setBulkStopConfirmOpen(true)}
                            title="仅停止正在录制的任务"
                          >
                            <StopCircle className="h-3.5 w-3.5" />
                            停止录制
                          </Button>
                        )}
                        {selectedDeletableIds.length > 0 && (
                          <Button
                            type="button"
                            variant="outline"
                            size="sm"
                            className="h-8 shrink-0"
                            onClick={() => setBulkDeleteConfirmOpen(true)}
                            title="删除任务记录；等待中的任务会被取消，录像文件不会删除"
                          >
                            <Trash2 className="h-3.5 w-3.5" />
                            删除记录
                          </Button>
                        )}
                        <Button type="button" variant="ghost" size="sm" className="h-8 shrink-0" onClick={clearSelection}>
                          取消选择
                        </Button>
                      </div>
                    )}
                  </div>

                  <div className="mt-4 hidden min-h-0 overflow-hidden rounded-lg border border-border bg-card lg:block lg:flex-1">
                    <ResizableTable layout={layout} containerClassName="max-h-[60vh] overscroll-contain pb-14 lg:max-h-none lg:h-full">
                      <TableHeader className="[&_th]:sticky [&_th]:top-0 [&_th]:z-10 [&_th]:border-b [&_th]:bg-surface">
                        <TableRow className="bg-surface hover:bg-surface">
                          <TableHead className="px-3">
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
                          <ResizableTableHead columnId="displayName" />
                          <ResizableTableHead columnId="channel" />
                          <ResizableTableHead columnId="status" />
                          <ResizableTableHead columnId="time" />
                          <ResizableTableHead columnId="duration" />
                          <ResizableTableHead columnId="size" className="text-right" />
                          <ResizableTableHead columnId="tsCheck" />
                          <TableHead className="right-0 !z-20 bg-surface px-0.5 pr-2 text-right shadow-[-1px_0_hsl(var(--border))]">操作</TableHead>
                        </TableRow>
                      </TableHeader>
                      <TableBody>
                        {pagedTasks.length === 0 ? (
                          <TableRow>
                            <TableCell colSpan={layout.visibleColumns.length} className="h-32 text-center text-[13px] text-muted-foreground">
                              {emptyMessage}
                            </TableCell>
                          </TableRow>
                        ) : (
                          rows.map(({ task, display, channel, selected, timeDisplay, timeTitle, secondary, channelTitle }) => {
                            const { normalizedStatus, plannedDuration, recordedDuration, progress, activeRetry } = display

                            return (
                              <TableRow key={task.id} data-state={selected ? 'selected' : undefined} className={cn('group', layout.compact ? 'h-11' : 'h-[62px]')}>
                                <TableCell className="px-3">
                                  <input
                                    type="checkbox"
                                    className="h-4 w-4 accent-primary"
                                    checked={selected}
                                    onChange={() => toggleTaskSelection(task.id)}
                                    aria-label={`选择任务 ${task.displayName || task.id}`}
                                  />
                                </TableCell>
                                <ResizableTableCell columnId="id" className="font-mono text-xs text-muted-foreground">
                                  {task.id}
                                </ResizableTableCell>
                                <ResizableTableCell columnId="displayName" className="min-w-0">
                                  <div className="flex min-w-0 flex-col gap-0.5">
                                    {renderTaskName(task)}
                                    <div className="flex min-w-0 items-center gap-1.5 text-[11.5px] leading-4 text-muted-foreground">
                                      {!showIdColumn && <span className="shrink-0 tabular-nums">#{task.id}</span>}
                                      {!showIdColumn && <span aria-hidden="true">·</span>}
                                      <span className="truncate" title={secondary}>{secondary}</span>
                                    </div>
                                    {(task.retryOfTaskId != null || isAutoRetry(task) || activeRetry) && (
                                      <TaskRetryInfo task={task} linkParent activeRetry={activeRetry} />
                                    )}
                                  </div>
                                </ResizableTableCell>
                                <ResizableTableCell columnId="channel" className="min-w-0">
                                  <div title={channelTitle}>
                                    <TaskChannelIdentity
                                      channelId={task.channelId}
                                      channelName={task.channelName}
                                      channel={channel}
                                    />
                                  </div>
                                </ResizableTableCell>
                                <ResizableTableCell columnId="status">
                                  <TaskStatusIndicator status={normalizedStatus} skipped={task.isSkipped} />
                                  <TaskStatusDetail task={task} status={normalizedStatus} runtime={runtime} onViewFailure={onViewFailure} />
                                </ResizableTableCell>
                                <ResizableTableCell columnId="time" className="min-w-0">
                                  <div className="flex min-w-0 flex-col gap-0.5" title={timeTitle}>
                                    <span className="whitespace-nowrap text-[13px] font-medium leading-5 text-foreground/90 tabular-nums">
                                      {timeDisplay.first}
                                    </span>
                                    <span className="text-xs leading-4 text-muted-foreground">{timeDisplay.second}</span>
                                  </div>
                                </ResizableTableCell>
                                <ResizableTableCell columnId="duration">
                                  <TaskProgress
                                    recordedDuration={recordedDuration}
                                    plannedDuration={plannedDuration}
                                    progress={progress}
                                    status={normalizedStatus}
                                    pending={normalizedStatus === 'Pending'}
                                  />
                                </ResizableTableCell>
                                <ResizableTableCell columnId="size" className="text-right">
                                  {normalizedStatus === 'Pending' ? (
                                    <span className="text-xs text-muted-foreground">—</span>
                                  ) : (
                                    <div className="flex flex-col items-end gap-0.5">
                                      <span className={cn(
                                        'whitespace-nowrap font-semibold leading-5 tabular-nums',
                                        normalizedStatus === 'Recording' && display.ratePending
                                          ? 'text-xs font-normal text-muted-foreground'
                                          : 'text-[13px] text-foreground',
                                      )}>
                                        {display.bitrateDisplay}
                                      </span>
                                      {task.bytesWritten > 0 && (
                                        <span className="whitespace-nowrap text-xs leading-4 text-muted-foreground">
                                          {formatTaskBytes(task.bytesWritten)}
                                        </span>
                                      )}
                                    </div>
                                  )}
                                </ResizableTableCell>
                                <ResizableTableCell columnId="tsCheck">
                                  <TsVerdictCell task={task} status={normalizedStatus} onOpen={() => setTsDialogTaskId(task.id)} />
                                  {task.tsCheck && !layout.compact && (
                                    <div className="truncate text-[11px] leading-4 text-muted-foreground">
                                      {tsCodecText(task.tsCheck)}
                                    </div>
                                  )}
                                </ResizableTableCell>
                                <TableCell className="sticky right-0 z-10 bg-card group-hover:bg-muted group-data-[state=selected]:bg-secondary px-0.5 text-right shadow-[-1px_0_hsl(var(--border))]">
                                  {renderActions(task, display)}
                                </TableCell>
                              </TableRow>
                            )
                          })
                        )}
                      </TableBody>
                    </ResizableTable>
                  </div>

                  <div className="mt-3 lg:hidden">
                    {pagedTasks.length === 0 ? (
                      <div className="flex h-32 items-center justify-center rounded-lg border border-border bg-card px-4 text-center text-[13px] text-muted-foreground">
                        {emptyMessage}
                      </div>
                    ) : (
                      <div className="divide-y divide-border/70 overflow-hidden rounded-lg border border-border bg-card">
                        {rows.map(({ task, display, channel, selected, timeDisplay, timeTitle, secondary, channelTitle }) => {
                          const normalizedStatus = display.normalizedStatus
                          const untilStart = display.start - now.getTime()
                          const reason = runtime?.pendingReasons[task.id]
                          const showStartCountdown = untilStart > 0 && !isAutoRetry(task) && (!reason || reason === 'scheduled')
                          const pendingDetail = showStartCountdown
                            ? `${formatDuration(untilStart)} 后开始`
                            : pendingLabel(task, reason ?? 'dispatch', now.getTime())

                          return (
                            <div key={task.id} className={cn('space-y-2.5 p-3.5 transition-colors', selected && 'bg-secondary/35')}>
                              <div className="flex items-start gap-2.5">
                                <input
                                  type="checkbox"
                                  className="mt-1 h-4 w-4 shrink-0 accent-primary"
                                  checked={selected}
                                  onChange={() => toggleTaskSelection(task.id)}
                                  aria-label={`选择任务 ${task.displayName || task.id}`}
                                />
                                <div className="min-w-0 flex-1 space-y-1.5">
                                  <div className="flex min-w-0 items-center gap-2">
                                    <TaskStatusIndicator status={normalizedStatus} skipped={task.isSkipped} />
                                    <div className="min-w-0 flex-1">{renderTaskName(task)}</div>
                                    <span className="shrink-0 text-[11px] tabular-nums text-muted-foreground">#{task.id}</span>
                                  </div>
                                  <div title={channelTitle}>
                                    <TaskChannelIdentity
                                      channelId={task.channelId}
                                      channelName={task.channelName}
                                      channel={channel}
                                    />
                                  </div>
                                  <div className="min-w-0 truncate text-[11px] leading-4 text-muted-foreground" title={secondary}>
                                    {secondary}
                                  </div>
                                  {(task.retryOfTaskId != null || isAutoRetry(task) || display.activeRetry) && (
                                    <TaskRetryInfo task={task} linkParent activeRetry={display.activeRetry} />
                                  )}
                                  <div className="flex flex-wrap items-center gap-x-2 gap-y-0.5 text-xs tabular-nums" title={timeTitle}>
                                    <span className="font-medium text-foreground/85">{timeDisplay.first}</span>
                                    <span className="text-muted-foreground">{timeDisplay.second}</span>
                                  </div>
                                  {normalizedStatus === 'Failed' && task.errorMessage && (
                                    <button className="block w-full truncate text-left text-xs text-destructive hover:underline" onClick={() => onViewFailure(task)}>
                                      {task.errorMessage}
                                    </button>
                                  )}
                                  {normalizedStatus === 'Recording' && (
                                    <>
                                      <TaskStatusDetail task={task} status={normalizedStatus} runtime={runtime} onViewFailure={onViewFailure} />
                                      <TaskProgress
                                        recordedDuration={display.recordedDuration}
                                        plannedDuration={display.plannedDuration}
                                        progress={display.progress}
                                        status={normalizedStatus}
                                      />
                                    </>
                                  )}
                                  {normalizedStatus === 'Pending' && (
                                    <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs">
                                      <span className="text-muted-foreground">计划 {formatPlannedDuration(display.plannedDuration)}</span>
                                      {pendingDetail && <span className="tabular-nums text-muted-foreground">{pendingDetail}</span>}
                                    </div>
                                  )}
                                  {normalizedStatus !== 'Pending' && normalizedStatus !== 'Recording' && (
                                    <TaskProgress
                                      recordedDuration={display.recordedDuration}
                                      plannedDuration={display.plannedDuration}
                                      progress={display.progress}
                                      status={normalizedStatus}
                                    />
                                  )}
                                  <div className="flex items-center justify-between gap-2 pt-0.5">
                                    <div className="flex min-w-0 flex-wrap items-center gap-x-2.5 gap-y-1 text-xs tabular-nums">
                                      {normalizedStatus === 'Recording' && (
                                        <span className={cn(display.ratePending ? 'text-muted-foreground' : 'font-semibold text-foreground')}>{display.bitrateDisplay}</span>
                                      )}
                                      {task.bytesWritten > 0 && (
                                        <span className="text-muted-foreground">{formatTaskBytes(task.bytesWritten)}</span>
                                      )}
                                      {canOpenTsCheck(task, normalizedStatus) && (
                                        <TsVerdictCell task={task} status={normalizedStatus} onOpen={() => setTsDialogTaskId(task.id)} />
                                      )}
                                    </div>
                                    <div className="shrink-0">{renderActions(task, display)}</div>
                                  </div>
                                </div>
                              </div>
                            </div>
                          )
                        })}
                      </div>
                    )}
                  </div>

                  {!loading && !remote?.error && (totalPages > 1 || isHistory) && (
                    <div className="mt-4 flex shrink-0 flex-wrap items-center justify-between gap-3 text-xs text-muted-foreground">
                      <span>
                        <span className="hidden sm:inline">
                          {total === 0 ? '共 0 条' : `第 ${rangeStart}-${rangeEnd} 条，共 ${total} 条`}
                        </span>
                        <span className="sm:hidden">共 {total} 条</span>
                      </span>
                      <div className="ml-auto flex flex-wrap items-center gap-2">
                        <span className="hidden whitespace-nowrap sm:inline">每页 {PAGE_SIZE} 条</span>
                        <Button
                          type="button"
                          variant="outline"
                          size="sm"
                          className="h-8"
                          onClick={() => setPage(Math.max(1, currentPage - 1))}
                          disabled={currentPage <= 1}
                        >
                          <ChevronLeft className="h-3.5 w-3.5" />
                          上一页
                        </Button>
                        <span className="min-w-[72px] text-center tabular-nums">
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
                          <ChevronRight className="h-3.5 w-3.5" />
                        </Button>
                      </div>
                    </div>
                  )}
                </>
              )}
            </TabsContent>
          </Tabs>

      <TaskDetailsSheet
        taskId={drawerTaskId}
        task={drawerTask}
        error={drawerPage?.error}
        triggerRef={drawerTrigger}
        onTaskChange={setDrawerTaskId}
        status={drawerTask && drawerDisplay && (
          <>
            <TaskStatusIndicator status={drawerDisplay.normalizedStatus} skipped={drawerTask.isSkipped} />
            {(drawerDisplay.normalizedStatus === 'Pending' || drawerDisplay.normalizedStatus === 'Recording') && (
              <TaskStatusDetail task={drawerTask} status={drawerDisplay.normalizedStatus} runtime={runtime} onViewFailure={onViewFailure} />
            )}
          </>
        )}
        progress={drawerDisplay && (
          <TaskProgress
            recordedDuration={drawerDisplay.recordedDuration}
            plannedDuration={drawerDisplay.plannedDuration}
            progress={drawerDisplay.progress}
            status={drawerDisplay.normalizedStatus}
            pending={drawerDisplay.normalizedStatus === 'Pending'}
          />
        )}
        bitrate={drawerDisplay?.bitrateDisplay}
        activeRetry={drawerDisplay?.activeRetry}
        onEdit={drawerDisplay?.canEditTaskTime ? openTaskTimeEditor : undefined}
        onChangeEnd={drawerDisplay?.canEditEndTime ? openEndTimeEditor : undefined}
        onStop={task => setStopConfirmOpen({ isOpen: true, taskId: task.id })}
        onCancel={setCancelTarget}
        onRetry={drawerDisplay?.canRetry ? openRetry : undefined}
        playback={drawerTask && (
          <PlayLinkMenu
            withLabel
            path={getTaskPlayPath(drawerTask)}
            name={getTaskDownloadFileName(drawerTask)}
            recordingInfo={drawerTask.bytesWritten > 0 ? {
              fileName: getTaskDownloadFileName(drawerTask),
              fileSizeBytes: drawerTask.bytesWritten,
              durationSeconds: drawerTask.pcrElapsedSeconds ?? null,
            } : null}
          />
        )}
      />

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

      <Dialog open={bulkEndTimeEditor !== null} onOpenChange={(open) => { if (!open && !bulkEndTimeEditor?.saving) setBulkEndTimeEditor(null) }}>
        <DialogContent className="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-[440px]">
          <DialogHeader>
            <DialogTitle>批量修改结束时间</DialogTitle>
            <DialogDescription>
              将统一修改 {bulkEndTimeEditor?.taskIds.length ?? 0} 个等待中或录制中的任务结束时间；不满足规则的任务会被跳过。
              {bulkEndTimeEditor && bulkEndTimeEditor.skippedCount > 0
                ? ` 另有 ${bulkEndTimeEditor.skippedCount} 条已结束或不支持修改的任务不会修改。`
                : ''}
            </DialogDescription>
          </DialogHeader>
          <div className="space-y-4">
            <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm text-muted-foreground">
              <span>已选任务：<span className="font-medium text-foreground">{bulkEndTimeEditor?.taskIds.length ?? 0}</span> 条</span>
              {bulkEndTimeTasks.length > 0 && (
                <span>
                  等待中 {bulkEndTimeTasks.filter((task) => normalizeStatus(task.status) === 'Pending').length} 条
                  {' · '}
                  录制中 {bulkEndTimeTasks.filter((task) => normalizeStatus(task.status) === 'Recording').length} 条
                </span>
              )}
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
                    disabled={bulkEndTimeEditor?.saving}
                    onClick={() => addBulkEndTimeMinutes(minutes)}
                  >
                    +{minutes < 60 ? `${minutes} 分钟` : `${minutes / 60} 小时`}
                  </Button>
                ))}
              </div>
            </div>
            <div className="space-y-1">
              <div className="text-sm font-medium">新的结束时间</div>
              <DateTimePicker
                date={bulkEndTimeEditor?.endTime}
                setDate={(endTime) => updateBulkEndTimeDraft({ endTime })}
              />
            </div>
            {bulkEndTimeEditor?.error && <p role="alert" className="text-sm text-destructive">{bulkEndTimeEditor.error}</p>}
            <DialogFooter className="gap-2 sm:gap-0">
              <Button type="button" variant="outline" onClick={() => setBulkEndTimeEditor(null)} disabled={bulkEndTimeEditor?.saving}>
                取消
              </Button>
              <Button type="button" onClick={() => void onSaveBulkEndTime()} disabled={bulkEndTimeEditor?.saving}>
                {bulkEndTimeEditor?.saving ? '保存中…' : `修改 ${bulkEndTimeEditor?.taskIds.length ?? 0} 条任务`}
              </Button>
            </DialogFooter>
          </div>
        </DialogContent>
      </Dialog>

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
      </TooltipProvider>
    )
}

export default TasksPage
