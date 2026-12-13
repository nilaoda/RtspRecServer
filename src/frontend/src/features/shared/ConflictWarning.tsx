import type { ConflictInterval, ConflictPreviewRequest } from '../../types'
import { formatDateTime } from './format'
import { useConflictPreview } from './useConflictPreview'

export function ConflictTimeRange({ interval }: { interval: ConflictInterval }) {
  const start = formatDateTime(new Date(interval.startTime))
  const end = formatDateTime(new Date(interval.endTime))
  const sameDay = start.slice(0, 10) === end.slice(0, 10)
  return <>{start} 至 {sameDay ? end.slice(11) : end}</>
}

export function ConflictWarning({ request }: { request: ConflictPreviewRequest | null }) {
  const { preview, loading, error } = useConflictPreview(request)
  if (!request) return null
  const first = preview?.conflicts[0]
  if (preview && first) {
    return (
      <p role="status" className="rounded-md bg-amber-500/10 px-3 py-2 text-xs leading-5 text-amber-800 dark:text-amber-200">
        <strong className="block font-medium">可能超出并发上限，仍可提交。</strong>
        首个冲突时段：<ConflictTimeRange interval={first} />。收流 {first.sources}/{preview.sourceLimit} 路，
        写入 {first.writers}/{preview.writerLimit} 个。{preview.estimated && '结果为估算。'}
      </p>
    )
  }
  return (
    <p role="status" className="text-xs leading-5 text-muted-foreground">
      {loading ? '正在检查并发冲突…' : error || preview?.truncated ? '暂时无法检查并发冲突，仍可提交。'
        : `未发现并发冲突${preview?.estimated ? '（估算）' : ''}。`}
    </p>
  )
}
