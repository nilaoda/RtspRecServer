import type { RecordingStatus, RecordingTaskDto, TaskWaitReason } from '../../types'

export type RecordingStatusKey = 'Pending' | 'Recording' | 'Completed' | 'Failed' | 'Stopped'

const statusKeys: RecordingStatusKey[] = ['Pending', 'Recording', 'Completed', 'Failed', 'Stopped']

export const normalizeStatus = (status: RecordingStatus): RecordingStatusKey =>
  typeof status === 'number' ? statusKeys[status] ?? 'Pending' : statusKeys.includes(status) ? status : 'Pending'

export const isAutoRetry = (task: RecordingTaskDto) => (task.autoRetryAttempt ?? 0) > 0

export const retryRootId = (task: RecordingTaskDto) => task.retryRootTaskId ?? task.retryOfTaskId ?? task.id

export function activeRetriesByRoot(tasks: RecordingTaskDto[]) {
  const retries = new Map<number, RecordingTaskDto>()
  for (const task of tasks) {
    if (task.retryOfTaskId == null && task.retryRootTaskId == null) continue
    const status = normalizeStatus(task.status)
    if (status === 'Pending' || status === 'Recording') retries.set(retryRootId(task), task)
  }
  return retries
}

export const waitReasonLabel: Record<TaskWaitReason, string> = {
  retryBackoff: '等待重试',
  scheduled: '未到开始时间',
  catchup: '等待回看片段生成',
  sourceLimit: '等待收流名额',
  writerLimit: '等待写盘名额',
  dispatch: '等待调度',
}

export function pendingLabel(task: RecordingTaskDto, reason: TaskWaitReason | undefined, now: number) {
  const notBefore = Date.parse(task.retryNotBefore ?? '')
  if (notBefore > now) return `${Math.ceil((notBefore - now) / 1000)} 秒后重试`
  // 运行快照可能比校时后的倒计时晚一拍，截止后不再显示退避。
  if (notBefore <= now && (!reason || reason === 'retryBackoff')) return waitReasonLabel.dispatch
  return reason ? waitReasonLabel[reason] : null
}

export const getRecordedDurationMs = (task: RecordingTaskDto, now: number, startedAt: number, finishedAt: number) => {
  const hasRecordedData = task.bytesWritten > 0 || (task.pcrElapsedSeconds ?? 0) > 0
  const hasHlsLookback = task.isHls && (!task.isLive || task.isLookback)
  if (task.pcrElapsedSeconds != null &&
      (task.pcrElapsedSeconds > 0 || (hasHlsLookback && task.pcrElapsedSeconds === 0))) {
    return task.pcrElapsedSeconds * 1000
  }
  if (hasHlsLookback && hasRecordedData) return null
  if (!hasRecordedData || !Number.isFinite(startedAt)) return 0
  const end = normalizeStatus(task.status) === 'Recording' ? now : Number.isFinite(finishedAt) ? finishedAt : now
  return Math.max(0, end - startedAt)
}

export const getRecordingBitrateKbps = (task: RecordingTaskDto, now: number) => {
  if (task.currentBitrateKbps && task.currentBitrateKbps > 0) return task.currentBitrateKbps

  // HLS 直播首批可能是积压分片，等后端测得完整写入周期再显示速率。
  if (task.isHls && task.isLive && normalizeStatus(task.status) === 'Recording') return 0

  const startedAt = Date.parse(task.startedAt ?? '')
  if (!Number.isFinite(startedAt) || task.bytesWritten === 0) return 0

  const durationSeconds = Math.max(1, (now - startedAt) / 1000)
  return (task.bytesWritten * 8) / (durationSeconds * 1000)
}
