import type { RecordingFileInfo } from '../../types'

export type RecordingFilters = {
  query: string
  dateMode: 'single' | 'range' | '7' | '30'
  start: string
  end: string
  size: 'all' | 'zero' | 'small'
  unlinked: boolean
}

export const initialFilters: RecordingFilters = {
  query: '', dateMode: 'single', start: '', end: '', size: 'all', unlinked: false,
}

export type RecordingOrder = 'newest' | 'oldest' | 'largest' | 'smallest'

export function filterRecordings(records: RecordingFileInfo[], filters: RecordingFilters, order: RecordingOrder, now: Date) {
  const query = filters.query.trim().toLowerCase()
  let from = -Infinity
  let until = Infinity
  if (filters.dateMode === '7' || filters.dateMode === '30') {
    until = now.getTime() - Number(filters.dateMode) * 24 * 60 * 60 * 1000
  } else {
    if (filters.start) from = Date.parse(`${filters.start}T00:00:00`)
    const end = filters.dateMode === 'single' ? filters.start : filters.end
    if (end) {
      const lastDay = new Date(`${end}T00:00:00`)
      until = lastDay.setDate(lastDay.getDate() + 1)
    }
  }

  const visible = records.filter(record => {
    if (query && !record.fileName.toLowerCase().includes(query)) return false
    if (filters.unlinked && record.taskId != null) return false
    if (filters.size === 'zero' && record.fileSizeBytes !== 0) return false
    if (filters.size === 'small' && (record.fileSizeBytes <= 0 || record.fileSizeBytes >= 10 * 1024 * 1024)) return false
    const time = Date.parse(record.recordedAt)
    return time >= from && time < until
  })
  return visible.sort((left, right) => {
    switch (order) {
      case 'newest': return Date.parse(right.recordedAt) - Date.parse(left.recordedAt)
      case 'oldest': return Date.parse(left.recordedAt) - Date.parse(right.recordedAt)
      case 'largest': return right.fileSizeBytes - left.fileSizeBytes
      case 'smallest': return left.fileSizeBytes - right.fileSizeBytes
    }
  })
}
