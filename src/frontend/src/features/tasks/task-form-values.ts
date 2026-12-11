import type { ChannelConfig, CreateTaskPayload, RecordingTaskDto } from '../../types'
import { toLocalIsoString } from '../shared/format.ts'
import { isHuaweiRtspSource, isRtspSource } from '../shared/recording-source.ts'

export type TaskRtspOptions = Pick<CreateTaskPayload, 'preferRtspLiveRecording' | 'allowRtspPlaybackExtension'>

export type TaskFormInitialValues = TaskRtspOptions & {
  channelId?: number
  channelName?: string
  channelSourceKey?: string
  startTime?: Date
  endTime?: Date
  originalStartTime?: string
  originalEndTime?: string
  taskName?: string
  isLookback?: boolean
}

export const hasChannelSourceKey = (value: string | null | undefined): value is string =>
  typeof value === 'string' && value.trim().length > 0

export const getTaskFormInitialValues = (task: RecordingTaskDto): TaskFormInitialValues => {
  const displayName = task.displayName?.trim() ?? ''
  const taskName = task.taskName?.trim() ?? ''

  return {
    channelId: task.channelId,
    channelName: task.channelName,
    ...(hasChannelSourceKey(task.channelSourceKey) ? { channelSourceKey: task.channelSourceKey } : {}),
    startTime: new Date(task.startTime),
    endTime: new Date(task.endTime),
    originalStartTime: task.startTime,
    originalEndTime: task.endTime,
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

// 频道名不是录制源标识。首次预选和提交时都核对记录下来的 ID + 源 key。
export const resolveTaskCopyChannel = (
  channels: readonly ChannelConfig[],
  channelId: string | number | undefined,
  sourceKey: string | undefined,
) => hasChannelSourceKey(sourceKey)
  ? channels.find((channel) => String(channel.id) === String(channelId) && channel.sourceKey === sourceKey)
  : undefined

export const getTaskCopyRtspOptions = (
  original: TaskFormInitialValues | undefined,
  channel: ChannelConfig | undefined,
  defaults: TaskRtspOptions | null,
  overrides: TaskRtspOptions = {},
): TaskRtspOptions => {
  if (!channel || !isRtspSource(channel.url)) return {}

  const sameSource = original?.channelId === channel.id &&
    hasChannelSourceKey(original.channelSourceKey) && original.channelSourceKey === channel.sourceKey
  // 普通 RTSP 默认由后端决定；华为 RTSP 则沿用任务表单已有的可选策略。
  const huaweiRtsp = isHuaweiRtspSource(channel.url)
  const preferRtspLiveRecording = (huaweiRtsp ? overrides.preferRtspLiveRecording : undefined)
    ?? (sameSource ? original.preferRtspLiveRecording : undefined)
    ?? (huaweiRtsp ? defaults?.preferRtspLiveRecording : undefined)
  const allowRtspPlaybackExtension = (huaweiRtsp ? overrides.allowRtspPlaybackExtension : undefined)
    ?? (sameSource ? original.allowRtspPlaybackExtension : undefined)
    ?? (huaweiRtsp ? defaults?.allowRtspPlaybackExtension : undefined)
  return {
    ...(preferRtspLiveRecording !== undefined ? { preferRtspLiveRecording } : {}),
    ...(allowRtspPlaybackExtension !== undefined ? { allowRtspPlaybackExtension } : {}),
  }
}

/** 时间选择器只能编辑到秒；未改变所显示的时间时保留服务端原始精度。 */
export const serializeTaskFormTime = (value: Date, original?: string): string =>
  original !== undefined && Math.floor(value.getTime() / 1000) === Math.floor(Date.parse(original) / 1000)
    ? original
    : toLocalIsoString(value)

const subMillisecondTicks = (time: string) =>
  Number((/\.(\d+)(?:Z|[+-]\d{2}:\d{2})?$/i.exec(time)?.[1] ?? '').slice(3, 7).padEnd(4, '0'))

/** 比较实际要发往 API 的时间；Date 无法区分同一毫秒内的 .NET tick。 */
export const compareTaskTimes = (left: string, right: string) => {
  const milliseconds = Date.parse(left) - Date.parse(right)
  return milliseconds === 0 ? subMillisecondTicks(left) - subMillisecondTicks(right) : milliseconds
}
