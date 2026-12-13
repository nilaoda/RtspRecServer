import { useState } from 'react'
import { Link } from 'react-router-dom'
import { toast } from 'sonner'

import { useAppContext } from '../../app/context'
import { cancelTaskRetry } from '../../services/api'
import type { RecordingTaskDto } from '../../types'
import { isAutoRetry, normalizeStatus } from './recording-task'
import {
  AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription,
  AlertDialogFooter, AlertDialogHeader, AlertDialogTitle,
} from '@/components/ui/alert-dialog'

const retryLabel = (task: RecordingTaskDto) => isAutoRetry(task) ? `自动重试第 ${task.autoRetryAttempt} 次` : '手动重试'

export function TaskRetryInfo({ task, linkParent, activeRetry }: {
  task: RecordingTaskDto
  linkParent?: boolean
  activeRetry?: RecordingTaskDto
}) {
  const parent = task.retryOfTaskId
  const isRetry = parent != null || isAutoRetry(task)
  if (!isRetry && !activeRetry) return null
  return (
    <span className="flex flex-wrap items-baseline gap-x-1 text-xs text-muted-foreground">
      {isRetry && retryLabel(task)}
      {parent != null && (
        <span>来自 {linkParent
          ? <Link className="text-primary underline underline-offset-2" to={`/tasks?task=${parent}`}>#{parent}</Link>
          : `#${parent}`}</span>
      )}
      {activeRetry && (
        <Link className="text-primary hover:underline" to={`/tasks?task=${activeRetry.id}`}>
          {retryLabel(activeRetry)} #{activeRetry.id} · {normalizeStatus(activeRetry.status) === 'Recording' ? '录制中' : '等待中'}
        </Link>
      )}
    </span>
  )
}

export function CancelTaskDialog({ task, onClose }: { task: RecordingTaskDto; onClose: () => void }) {
  const { deleteTask, reloadTasks } = useAppContext()
  const [submitting, setSubmitting] = useState(false)
  const automatic = isAutoRetry(task)
  const action = automatic ? '取消自动重试' : '取消任务'

  const confirm = async () => {
    if (submitting) return
    setSubmitting(true)
    try {
      if (automatic) {
        const stopped = await cancelTaskRetry(task.id)
        toast.success(`已取消自动重试 #${stopped.id}`)
      } else {
        await deleteTask(task.id)
      }
    } catch {
      // 请求层已提示失败原因；任务也可能已开始录制。
    } finally {
      if (automatic) void reloadTasks()
      onClose()
    }
  }

  return (
    <AlertDialog open onOpenChange={open => { if (!open && !submitting) onClose() }}>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle>确认{action}？</AlertDialogTitle>
          <AlertDialogDescription>
            {automatic
              ? `将停止等待中的自动重试 #${task.id}，保留任务记录，不影响之前的录像。`
              : '此操作将取消排队中的任务。'}
          </AlertDialogDescription>
        </AlertDialogHeader>
        <AlertDialogFooter>
          <AlertDialogCancel disabled={submitting}>返回</AlertDialogCancel>
          <AlertDialogAction disabled={submitting} className="bg-destructive hover:bg-destructive/90" onClick={event => {
            event.preventDefault()
            void confirm()
          }}>
            {submitting ? '取消中…' : action}
          </AlertDialogAction>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}
