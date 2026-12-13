import type { RecordingTaskDto } from '../../types'
import type { RecordingStatusKey } from '../shared/recording-task'

export const tabStatuses: Record<'active' | 'completed', RecordingStatusKey[]> = {
  active: ['Recording', 'Pending'],
  completed: ['Completed', 'Failed', 'Stopped'],
}

export const statusLabel: Record<RecordingStatusKey, string> = {
  Pending: '等待中',
  Recording: '录制中',
  Completed: '已完成',
  Failed: '失败',
  Stopped: '已停止',
}

export const sourceLabels: Record<string, string> = { manual: '手动录制', timer: '定时规则', auto: 'EPG 自动录制' }
export const rangeLabels: Record<string, string> = {
  next: '24 小时内开录', recent: '近 24 小时结束', today: '今天', yesterday: '昨天', week: '近 7 天', custom: '自定义日期',
}

export const dayMs = 24 * 60 * 60 * 1000

export function taskFilters(params: URLSearchParams, now: Date) {
  const tab = params.get('tab') === 'completed' ? 'completed' : 'active'
  const status = tabStatuses[tab].find(value => value === params.get('status'))
  const source = Object.keys(sourceLabels).find(value => value === params.get('source'))
  const range = ['today', 'yesterday', 'week', 'custom', tab === 'active' ? 'next' : 'recent']
    .find(value => value === params.get('range'))
  const query = params.get('q') ?? ''
  const start = range === 'custom' ? params.get('start') ?? '' : ''
  const end = range === 'custom' ? params.get('end') ?? '' : ''
  const midnight = (offset: number) => new Date(now.getFullYear(), now.getMonth(), now.getDate() + offset).getTime()
  let from: number | undefined
  let until: number | undefined
  if (range === 'custom') {
    if (start) from = Date.parse(`${start}T00:00:00`)
    if (end) {
      const lastDay = new Date(`${end}T00:00:00`)
      until = lastDay.setDate(lastDay.getDate() + 1)
    }
  } else if (range === 'next') {
    // 包含已经到点但仍在等待调度的任务，与概览一致。
    until = now.getTime() + dayMs + 1
  } else if (range && range !== 'recent') {
    from = midnight(range === 'week' ? -6 : range === 'yesterday' ? -1 : 0)
    until = midnight(range === 'yesterday' ? 0 : 1)
  }
  return { tab, status, source, query, range, start, end, from, until } as const
}

export function taskFilterChips(filters: ReturnType<typeof taskFilters>) {
  const { query, status, source, range, start, end } = filters
  const chips: { key: string; label: string }[] = []
  if (query.trim()) chips.push({ key: 'q', label: `搜索：${query.trim()}` })
  if (status) chips.push({ key: 'status', label: statusLabel[status] })
  if (source) chips.push({ key: 'source', label: sourceLabels[source] })
  if (range) {
    let label = rangeLabels[range]
    if (range === 'custom' && (start || end)) {
      if (start && end) label = start === end ? start : `${start} 至 ${end}`
      else label = start ? `自 ${start} 起` : `截至 ${end}`
    }
    chips.push({ key: 'range', label })
  }
  return chips
}

export function historyQuery(filters: ReturnType<typeof taskFilters>, page: number, pageSize: number) {
  const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
  if (filters.query.trim()) params.set('q', filters.query.trim())
  if (filters.source) params.set('source', filters.source)
  if (filters.status) params.set('status', filters.status)
  if (filters.range === 'recent') params.set('finishedOnly', 'true')
  if (filters.from != null && Number.isFinite(filters.from)) params.set('from', new Date(filters.from).toISOString())
  if (filters.until != null && Number.isFinite(filters.until)) params.set('until', new Date(filters.until).toISOString())
  return params.toString()
}

export function matchesActiveTask(task: RecordingTaskDto, status: RecordingStatusKey, filters: ReturnType<typeof taskFilters>) {
  if (filters.status && filters.status !== status) return false
  const source = task.autoRecRuleId != null ? 'auto' : task.timerId != null ? 'timer' : 'manual'
  if (filters.source && source !== filters.source) return false
  const query = filters.query.trim().toLowerCase()
  if (query.startsWith('#')) {
    if (`#${task.id}` !== query) return false
  } else if (query && String(task.id) !== query &&
    ![task.displayName, task.channelName, task.taskName].some(value => value?.toLowerCase().includes(query))) {
    return false
  }
  if (!filters.range) return true
  const time = Date.parse(task.startTime)
  return (filters.from == null || time >= filters.from) && (filters.until == null || time < filters.until)
}
