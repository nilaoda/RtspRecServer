import { useMemo, useState } from 'react'
import { CalendarCheck, CalendarPlus, History } from 'lucide-react'
import type { EpgProgram } from '../types/epg'
import TaskFormDialog from '../../tasks/TaskFormDialog'
import type { TaskFormInitialValues } from '../../tasks/task-form-values'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { cn } from '@/lib/utils'

export default function RecordProgramButton({
  program,
  compact = false,
  className,
  isPast,
  reserved,
  prefillChannelId,
}: {
  program: EpgProgram
  compact?: boolean
  className?: string
  /** 节目是否已播完：由调用方按统一的 now 计算，避免本组件订阅每秒 tick */
  isPast: boolean
  /** 该节目是否已有预约中的任务：由调用方批量计算后传入 */
  reserved: boolean
  /** 自动匹配到的录制频道 ID（预填建议）：由调用方按频道计算后传入 */
  prefillChannelId?: number
}) {
  const [open, setOpen] = useState(false)
  const initialValues = useMemo<TaskFormInitialValues>(
    () => ({
      channelId: prefillChannelId,
      startTime: program.startTime,
      endTime: program.endTime,
      taskName: program.title,
    }),
    [prefillChannelId, program],
  )

  if (reserved) {
    return compact ? (
      <Badge
        variant="secondary"
        title="已预约"
        className={cn(
          'h-5 w-5 justify-center border-emerald-200 bg-emerald-100 p-0 text-emerald-700 dark:border-emerald-800 dark:bg-emerald-900/30 dark:text-emerald-400',
          className,
        )}
      >
        <CalendarCheck className="h-3 w-3" />
        <span className="sr-only">已预约</span>
      </Badge>
    ) : (
      <Badge
        variant="secondary"
        className={cn(
          'gap-1 border-emerald-200 bg-emerald-100 text-emerald-700 dark:border-emerald-800 dark:bg-emerald-900/30 dark:text-emerald-400',
          className,
        )}
      >
        <CalendarCheck className="h-3 w-3" />
        已预约
      </Badge>
    )
  }

  if (isPast) {
    // 已播出的节目都可以尝试回看录制：自动匹配只作预填建议，
    // 弹窗排除明确仅支持直播的频道，所选源仍需支持回看。
    return (
      <>
        {compact ? (
          <Button
            variant="ghost"
            size="icon"
            title="回看录制"
            className={cn('relative h-10 w-10 text-muted-foreground hover:text-primary sm:h-9 sm:w-9', className)}
            onClick={() => setOpen(true)}
          >
            <History className="h-4 w-4" />
            <span className="sr-only">回看录制</span>
          </Button>
        ) : (
          <Button variant="outline" size="sm" className={cn('gap-1.5', className)} onClick={() => setOpen(true)}>
            <History className="h-3.5 w-3.5" />
            回看录制
          </Button>
        )}
        {open && (
          <TaskFormDialog
            open={open}
            onOpenChange={setOpen}
            lookbackOnly
            initialValues={{
              channelId: prefillChannelId,
              startTime: program.startTime,
              endTime: program.endTime,
              taskName: program.title,
            }}
          />
        )}
      </>
    )
  }

  return (
    <>
      {compact ? (
        <Button
          variant="ghost"
          size="icon"
          title="预约录制"
          className={cn('relative h-10 w-10 text-muted-foreground hover:text-primary sm:h-9 sm:w-9', className)}
          onClick={() => setOpen(true)}
        >
          <CalendarPlus className="h-4 w-4" />
          <span className="sr-only">预约录制</span>
        </Button>
      ) : (
        <Button variant="outline" size="sm" className={cn('gap-1.5', className)} onClick={() => setOpen(true)}>
          <CalendarPlus className="h-3.5 w-3.5" />
          录制
        </Button>
      )}
      {open && <TaskFormDialog open={open} onOpenChange={setOpen} initialValues={initialValues} />}
    </>
  )
}