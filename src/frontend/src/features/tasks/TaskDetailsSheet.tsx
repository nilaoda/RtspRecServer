import { useEffect, useState, type ReactNode, type RefObject } from 'react'
import { Link } from 'react-router-dom'
import { Activity, Ban, CalendarClock, ChevronDown, FileText, Film, FolderSearch, History, Pencil, RefreshCw, StopCircle } from 'lucide-react'

import { useAppContext } from '../../app/context'
import { getTaskLog, getTaskMediaInfo } from '../../services/api'
import type { RecordingTaskDto } from '../../types'
import { Button } from '@/components/ui/button'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/components/ui/sheet'
import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
import ChannelLogo from '../shared/ChannelLogo'
import { formatBytes, formatDateTime } from '../shared/format'
import { isAutoRetry, normalizeStatus } from '../shared/recording-task'
import { TaskRetryInfo } from '../shared/TaskRetry'
import { TsCheckDetails } from './TsCheckDialog'
import { canLocateRecording, canUseRecording } from './task-actions'
import { useTaskPage } from './useTaskPage'

function taskTime(value?: string) {
  return value && Number.isFinite(Date.parse(value)) ? formatDateTime(new Date(value)) : '—'
}

type TextKind = 'media' | 'log'

function TaskText({ taskId, kind }: { taskId: number; kind: TextKind }) {
  const [result, setResult] = useState<{ content: string; truncated?: boolean; error?: string }>()

  useEffect(() => {
    const controller = new AbortController()
    const { signal } = controller
    const load = async () => {
      try {
        const data = kind === 'log'
          ? await getTaskLog(taskId, signal)
          : { content: await getTaskMediaInfo(taskId, { signal, silent: true }) }
        if (!signal.aborted) setResult(data ?? { content: '' })
      } catch (error) {
        if (signal.aborted) return
        const message = error instanceof Error ? error.message : '请稍后重试'
        setResult({ content: '', error: `加载失败：${message}` })
      }
    }
    void load()
    return () => controller.abort()
  }, [taskId, kind])

  if (!result) return <p role="status" className="text-muted-foreground">正在加载…</p>
  if (result.error) return <p role="alert" className="text-destructive">{result.error}</p>
  return (
    <>
      {result.truncated && <p className="mb-2 text-muted-foreground">日志较大，仅显示最后部分内容。</p>}
      <pre className="max-h-[45dvh] overflow-auto whitespace-pre-wrap rounded-md bg-muted/50 p-3 leading-5">
        {result.content || (kind === 'log' ? '暂无日志内容' : '暂无媒体信息')}
      </pre>
    </>
  )
}

function TaskTextSection({ taskId, kind }: { taskId: number; kind: TextKind }) {
  const [expanded, setExpanded] = useState(false)
  return (
    <section>
      <button type="button" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}
        className="flex w-full items-center gap-2 py-4 text-sm font-medium hover:text-primary">
        {kind === 'log' ? <><FileText className="size-4" />录制日志</> : <><Film className="size-4" />媒体信息</>}
        <ChevronDown className={`ml-auto size-4 transition-transform ${expanded ? 'rotate-180' : ''}`} />
      </button>
      {expanded && <div className="pb-4 text-xs"><TaskText taskId={taskId} kind={kind} /></div>}
    </section>
  )
}

// 只在用户继续追溯时读取上一条记录，不预取整条链，也不跟随循环引用。
function ParentTask({ id, seen, onSelect }: { id: number; seen: number[]; onSelect: (id: number) => void }) {
  const { taskRevision } = useAppContext()
  const [expanded, setExpanded] = useState(false)
  const cycle = seen.includes(id)
  const page = useTaskPage(null, expanded && !cycle ? String(id) : null, taskRevision)
  if (cycle) return <p className="text-muted-foreground">重试记录重复，已停止追溯。</p>
  if (!expanded) {
    return <Button variant="outline" size="sm" onClick={() => setExpanded(true)}>查看上一次任务 #{id}</Button>
  }
  const parent = page?.items[0]
  if (!parent) return <p role="status" className="text-muted-foreground">#{id} · {page?.error ?? '正在加载…'}</p>
  return (
    <>
      <div className="space-y-1 border-l-2 pl-3">
        <button type="button" className="text-left font-medium text-primary hover:underline" onClick={() => onSelect(id)}>
          #{id} · {parent.displayName || parent.taskName}
        </button>
        <p className="text-muted-foreground">{taskTime(parent.finishedAt ?? parent.startTime)} · {formatBytes(parent.bytesWritten)}</p>
        {parent.errorMessage && <p className="whitespace-pre-wrap text-destructive">{parent.errorMessage}</p>}
        <TaskRetryInfo task={parent} />
      </div>
      {parent.retryOfTaskId != null && <ParentTask id={parent.retryOfTaskId} seen={[...seen, id]} onSelect={onSelect} />}
    </>
  )
}

type TaskAction = (task: RecordingTaskDto) => void

type Props = {
  taskId: number | null
  task?: RecordingTaskDto
  error?: string
  triggerRef: RefObject<HTMLButtonElement | null>
  onTaskChange: (id: number | null) => void
  status: ReactNode
  progress: ReactNode
  bitrate?: string
  activeRetry?: RecordingTaskDto
  onEdit?: TaskAction
  onChangeEnd?: TaskAction
  onStop: TaskAction
  onCancel: TaskAction
  onRetry?: TaskAction
  playback: ReactNode
}

export default function TaskDetailsSheet({
  taskId, task, error, triggerRef, onTaskChange, status, progress, bitrate, activeRetry,
  onEdit, onChangeEnd, onStop, onCancel, onRetry, playback,
}: Props) {
  const { channels } = useAppContext()
  if (taskId === null) return null
  const state = task && normalizeStatus(task.status)
  const channel = task ? channels.find((item) => item.id === task.channelId) : undefined
  const usable = task && canUseRecording(task)

  return (
    <Sheet open onOpenChange={open => { if (!open) onTaskChange(null) }}>
      <SheetContent className="flex w-full flex-col gap-0 p-0 sm:max-w-[34rem]" onCloseAutoFocus={event => {
        event.preventDefault()
        triggerRef.current?.focus({ preventScroll: true })
      }}>
        <SheetHeader className="max-h-[32dvh] shrink-0 overflow-auto border-b px-5 py-4 pr-12 text-left sm:px-6 sm:pr-12">
          <div className="flex flex-wrap items-center gap-2">
            <SheetDescription className="text-xs">任务详情 · #{taskId}</SheetDescription>
            {status}
          </div>
          <SheetTitle className="leading-snug [overflow-wrap:anywhere]">{task?.displayName || task?.taskName || '录制任务'}</SheetTitle>
        </SheetHeader>
        {task ? (
          <div key={task.id} className="min-h-0 flex-1 divide-y overflow-y-auto overscroll-contain px-5 pb-6 text-sm [overflow-wrap:anywhere] sm:px-6">
            <section className="space-y-4 py-5">
              <div className="space-y-3 rounded-lg border bg-muted/30 p-3">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex min-w-0 flex-wrap items-center gap-2">
                    <ChannelLogo name={task.channelName} className="h-6 w-10" />
                    <span className="font-medium">{task.channelName} · #{task.channelId}</span>
                    {channel && <ChannelProtocolBadge url={channel.url} />}
                  </div>
                  <span className="text-xs text-muted-foreground">
                    {task.isLookback ? '回看' : task.isLive ? '直播' : '回放'} · {task.autoRecRuleId != null ? 'EPG 自动录制' : task.timerId != null ? '定时录制' : '手动录制'}
                  </span>
                </div>
                {!task.isSkipped && progress}
                <div className="flex flex-wrap justify-between gap-1 text-xs tabular-nums text-muted-foreground">
                  <span>已写入 {formatBytes(task.bytesWritten)}</span>
                  {state === 'Recording' && <span>写入速率 {bitrate}</span>}
                </div>
              </div>
              {task.errorMessage && (
                <div className="space-y-1 rounded-md border border-destructive/20 bg-destructive/5 p-3 text-destructive">
                  <h3 className="font-medium">{state === 'Failed' ? '失败原因' : '任务提示'}</h3>
                  <p className="whitespace-pre-wrap text-xs leading-5">{task.errorMessage}</p>
                </div>
              )}
              <div className="grid grid-cols-[auto_1fr_1fr] gap-x-3 gap-y-2 text-xs tabular-nums">
                <span />
                <span className="text-muted-foreground">开始时间</span>
                <span className="text-muted-foreground">结束时间</span>
                <span className="text-muted-foreground">计划</span>
                <span>{taskTime(task.startTime)}</span><span>{taskTime(task.endTime)}</span>
                <span className="text-muted-foreground">实际</span>
                <span>{taskTime(task.startedAt)}</span><span>{taskTime(task.finishedAt)}</span>
              </div>
              <div className="space-y-1 text-xs">
                <h3 className="text-muted-foreground">录制路径</h3>
                <p className="select-text font-mono leading-5">{task.filePath?.trim() || '暂无录制文件'}</p>
              </div>
              <div className="flex flex-wrap gap-2 empty:hidden">
                {onEdit && <Button size="sm" onClick={() => onEdit(task)}><Pencil />编辑任务</Button>}
                {onChangeEnd && <Button size="sm" variant="outline" onClick={() => onChangeEnd(task)}><CalendarClock />修改结束时间</Button>}
                {state === 'Pending' && <Button size="sm" variant="ghost" className="text-destructive" onClick={() => onCancel(task)}>
                  <Ban />{isAutoRetry(task) ? '取消自动重试' : '取消任务'}
                </Button>}
                {state === 'Recording' && <Button size="sm" variant="destructive" onClick={() => onStop(task)}><StopCircle />停止录制</Button>}
                {onRetry && <Button size="sm" onClick={() => onRetry(task)}><RefreshCw />重试任务</Button>}
                {usable && playback}
                {canLocateRecording(task) && (
                  <Button asChild size="sm" variant="outline">
                    <Link to={`/recordings?taskId=${task.id}`} state={{ fromTasks: true }}><FolderSearch />定位录像</Link>
                  </Button>
                )}
              </div>
            </section>
            {(task.retryOfTaskId != null || isAutoRetry(task) || activeRetry) && (
              <section className="space-y-3 py-4 text-xs">
                <h3 className="flex items-center gap-2 text-sm font-medium"><History className="size-4" />重试记录</h3>
                {activeRetry && <Button size="sm" variant="outline" onClick={() => onTaskChange(activeRetry.id)}>查看进行中的重试 #{activeRetry.id}</Button>}
                <TaskRetryInfo task={task} />
                {task.retryOfTaskId != null && <ParentTask id={task.retryOfTaskId} seen={[task.id]} onSelect={onTaskChange} />}
              </section>
            )}
            <section className="space-y-3 py-4">
              <h3 className="flex items-center gap-2 font-medium"><Activity className="size-4" />录制质量 · TS 检测</h3>
              {task.tsCheck ? <TsCheckDetails tsCheck={task.tsCheck} startedAt={task.startedAt} /> : (
                <p className="text-xs text-muted-foreground">{state === 'Recording' ? '正在等待检测数据…' : '暂无检测数据'}</p>
              )}
            </section>
            {usable && <TaskTextSection key={task.filePath} kind="media" taskId={task.id} />}
            {task.filePath?.trim() && <TaskTextSection kind="log" taskId={task.id} />}
          </div>
        ) : (
          <p role="status" className="p-6 text-sm text-muted-foreground">{error ?? '正在加载任务…'}</p>
        )}
      </SheetContent>
    </Sheet>
  )
}
