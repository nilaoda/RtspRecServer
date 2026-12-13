import type { RecordingTaskDto } from '../../types.ts'
import { normalizeStatus } from '../shared/recording-task.ts'
import { tabStatuses } from './task-filters.ts'

export function canUseRecording(task: RecordingTaskDto): boolean {
  return tabStatuses.completed.includes(normalizeStatus(task.status)) &&
    !task.isSkipped && Boolean(task.filePath?.trim()) && task.bytesWritten > 0
}
