import type { RecordingFileInfo } from '../../types'

export type RecordingGroup = {
  rootId: number
  files: RecordingFileInfo[]
  bytes: number
  seconds: number
  unknown: number
  estimated: boolean
  expanded: boolean
}

// 先筛选和排序，再按第一个匹配文件的位置插入组头。无关联文件始终独立显示。
export function recordingRows(files: RecordingFileInfo[], expanded: number[]) {
  const groups = new Map<number, RecordingGroup>()
  const open = new Set(expanded)
  for (const file of files) {
    if (file.taskId == null || file.retryRootTaskId == null) continue
    const rootId = file.retryRootTaskId
    if (!groups.has(rootId)) {
      groups.set(rootId, { rootId, files: [], bytes: 0, seconds: 0, unknown: 0, estimated: false, expanded: open.has(rootId) })
    }
  }

  const headers: (RecordingFileInfo | RecordingGroup)[] = []
  for (const file of files) {
    const group = file.taskId == null ? undefined : groups.get(file.retryRootTaskId ?? file.taskId)
    if (!group) {
      headers.push(file)
      continue
    }
    if (group.files.length === 0) headers.push(group)
    group.files.push(file)
    group.bytes += file.fileSizeBytes
    const seconds = file.recordedDurationSeconds
    if (seconds == null || !Number.isFinite(seconds) || seconds < 0) {
      group.unknown++
    } else {
      group.seconds += seconds
      if (file.recordedDurationEstimated) group.estimated = true
    }
  }

  const rows: (RecordingFileInfo | RecordingGroup)[] = []
  for (const header of headers) {
    rows.push(header)
    if ('files' in header && header.expanded) {
      for (const file of header.files) rows.push(file)
    }
  }
  return rows
}
