import type { RecordingTaskDto } from '../../types'

export type TaskFormInitialValues = {
  channelId?: number
  startTime?: Date
  endTime?: Date
  taskName?: string
  isLookback?: boolean
  preferRtspLiveRecording?: boolean
  allowRtspPlaybackExtension?: boolean
}

export const getTaskFormInitialValues = (task: RecordingTaskDto): TaskFormInitialValues => {
  const displayName = task.displayName?.trim() ?? ''
  const taskName = task.taskName?.trim() ?? ''

  return {
    channelId: task.channelId,
    startTime: new Date(task.startTime),
    endTime: new Date(task.endTime),
    taskName: displayName || taskName,
    isLookback: task.isLookback === true,
    ...(typeof task.preferRtspLiveRecording === 'boolean'
      ? { preferRtspLiveRecording: task.preferRtspLiveRecording }
      : {}),
    ...(typeof task.allowRtspPlaybackExtension === 'boolean'
      ? { allowRtspPlaybackExtension: task.allowRtspPlaybackExtension }
      : {}),
  }
}
