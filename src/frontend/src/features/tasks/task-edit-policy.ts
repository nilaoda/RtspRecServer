import type { RecordingStatusKey } from '../shared/recording-task'

export const canEditTaskTime = (status: RecordingStatusKey) => status === 'Pending'

export const canEditTaskEndTime = (
  status: RecordingStatusKey,
  isHls: boolean,
  isLive: boolean,
) => status === 'Pending' || (status === 'Recording' && (!isHls || isLive))
