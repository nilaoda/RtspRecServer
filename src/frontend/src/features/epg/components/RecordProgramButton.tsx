import { useMemo, useState } from 'react'
import { CalendarCheck, CalendarPlus, History } from 'lucide-react'
import { useAppContext } from '../../../app/context'
import { getRecordingSourceMode } from '../../shared/recording-source'
import type { EpgProgram } from '../types/epg'
import { findReservedTask, matchRecordingChannel } from '../lib/recording'
import TaskFormDialog, { type TaskFormInitialValues } from '../../tasks/TaskFormDialog'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { cn } from '@/lib/utils'

export default function RecordProgramButton({
  program,
  channelName,
  compact = false,
  className,
}: {
  program: EpgProgram
  channelName: string
  compact?: boolean
  className?: string
}) {
  const { channels, tasks, now } = useAppContext()
  const [open, setOpen] = useState(false)
  const reservedTask = findReservedTask(program, channelName, channels, tasks)
  const isPast = program.endTime.getTime() <= now.getTime()

  const matchedChannel = useMemo(
    () => matchRecordingChannel(channelName, channels),
    [channelName, channels],
  )
  const initialValues = useMemo<TaskFormInitialValues>(
    () => ({
      channelId: matchedChannel?.id,
      startTime: program.startTime,
      endTime: program.endTime,
      taskName: program.title,
    }),
    [matchedChannel, program],
  )

  if (reservedTask) {
    return (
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
    // 频道由用户在弹窗里自行选择（弹窗仅列出 RTSP 回放源频道）。
    const prefillChannelId =
      matchedChannel != null && getRecordingSourceMode(matchedChannel.url) === 'catchup'
        ? matchedChannel.id
        : undefined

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
      <TaskFormDialog open={open} onOpenChange={setOpen} initialValues={initialValues} />
    </>
  )
}