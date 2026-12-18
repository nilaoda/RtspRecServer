import { formatBytes, formatDateTime, formatDuration } from '../shared/format'
import type { RecordingTaskDto, TsCheckAnomalyEvent, TsCheckSummary, TsStreamTrack } from '../../types'
import { tsTrackText, tsVerdictClass, tsVerdictLabel } from './ts-display'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Separator } from '@/components/ui/separator'
import { cn } from '@/lib/utils'

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <div className="rounded-md border bg-muted/30 px-2 py-1.5">
      <div className="text-[10px] text-muted-foreground">{label}</div>
      <div className="truncate font-mono text-xs tabular-nums">{value}</div>
    </div>
  )
}

function QualityCount({ label, count, unit, recovered = false, unavailable = '暂无数据' }: {
  label: string
  count?: number | null
  unit: '包' | '次'
  recovered?: boolean
  unavailable?: string
}) {
  return (
    <div className="space-y-1 px-2">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className={cn('break-words text-sm font-medium tabular-nums',
        count == null && 'text-xs font-normal text-muted-foreground',
        count != null && count > 0 && (recovered ? 'text-emerald-700 dark:text-emerald-400' : 'text-destructive'))}>
        {count == null ? unavailable : <>{count.toLocaleString()} <span className="text-xs font-normal">{unit}</span></>}
      </dd>
    </div>
  )
}

function TrackList({ title, tracks, fallback }: { title: string; tracks?: TsStreamTrack[]; fallback?: string }) {
  return (
    <div className="space-y-1">
      <div className="text-xs text-muted-foreground">{title}</div>
      {tracks && tracks.length > 0 ? (
        <div className="flex flex-wrap gap-1.5">
          {tracks.map((track) => (
            <span
              key={`${track.pid}-${track.label}`}
              className="inline-flex items-center gap-1 rounded border bg-muted/40 px-1.5 py-0.5 text-[11px]"
            >
              {track.label}
              <span className="font-mono text-[10px] text-muted-foreground">
                0x{track.pid.toString(16).toUpperCase().padStart(4, '0')}
              </span>
            </span>
          ))}
        </div>
      ) : (
        <div className="text-xs">{fallback || tsTrackText(tracks) || '未识别'}</div>
      )}
    </div>
  )
}

export function TsCheckDetails({ tsCheck, startedAt }: { tsCheck: TsCheckSummary; startedAt?: string | null }) {
  const reception = tsCheck.udpReception
  const signal = tsCheck.upstreamSignal
  const startupTotal = tsCheck.startupAnomalies ?? tsCheck.startupContinuityGaps ?? 0
  const startupGaps = tsCheck.startupContinuityGaps ?? 0
  const anomalyEvents: TsCheckAnomalyEvent[] =
    tsCheck.anomalyEventDetails && tsCheck.anomalyEventDetails.length > 0
      ? tsCheck.anomalyEventDetails
      : (tsCheck.anomalyEvents ?? []).map((text) => ({ text }))
  // 优先使用检测器收到首包的绝对时间，旧数据回退到任务实际开始时间。
  const dataStartedAt = tsCheck.dataStartedAt ?? startedAt
  const startMs = dataStartedAt ? new Date(dataStartedAt).getTime() : Number.NaN
  const hasAbsoluteTime =
    Number.isFinite(startMs) &&
    (anomalyEvents.some((event) => event.isRelativeTime !== false && event.timeSeconds != null) ||
      (tsCheck.lastEventDetails?.isRelativeTime !== false && tsCheck.lastEventDetails?.timeSeconds != null))

  const formatOccurredAt = (event: TsCheckAnomalyEvent) => {
    if (
      event.timeSeconds == null ||
      event.isRelativeTime === false ||
      !Number.isFinite(event.timeSeconds) ||
      !Number.isFinite(startMs)
    ) {
      return null
    }
    const occurredAt = new Date(startMs + Math.max(0, event.timeSeconds) * 1000)
    if (Number.isNaN(occurredAt.getTime())) {
      return null
    }
    const milliseconds = occurredAt.getMilliseconds().toString().padStart(3, '0')
    return `${formatDateTime(occurredAt)}.${milliseconds}${event.isEstimatedTime ? '*' : ''}`
  }

  const lastEvent = tsCheck.lastEventDetails ?? (tsCheck.lastEvent ? { text: tsCheck.lastEvent } : null)
  const lastEventOccurredAt = lastEvent ? formatOccurredAt(lastEvent) : null

  return (
    <div className="space-y-4">
      <div className="flex items-center gap-2">
        <Badge variant="outline" className={cn('text-xs', tsVerdictClass(tsCheck.verdict))}>
          {tsVerdictLabel[tsCheck.verdict] ?? '未知'}
        </Badge>
        <span className="text-xs text-muted-foreground">
          错误 {tsCheck.errorCount} · 警告 {tsCheck.warningCount}
          {startupTotal > 0 && (
            <> · 启动异常 {startupTotal}（已忽略{startupGaps > 0 && startupGaps !== startupTotal ? `，其中丢包 ${startupGaps}` : ''}）</>
          )}
        </span>
      </div>

      {signal && (
        <div className="space-y-1 rounded-md border border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs leading-5">
          <div className="font-medium">疑似上游信号异常 · {signal.count} 次</div>
          <p>
            最近一次约在 {formatDuration(signal.timeSeconds * 1000)}，音视频中断约 {signal.durationMs} 毫秒，
            期间收到 {signal.nullPackets.toLocaleString()} 个空包。码流速率稳定，恢复时出现连续计数缺口。
          </p>
        </div>
      )}

      <div className="divide-y rounded-md border">
        <dl className="grid grid-cols-2 divide-x py-2">
          <QualityCount label="TEI 传输错误" count={tsCheck.transportErrors} unit="包" />
          <QualityCount label="CC 连续计数缺口" count={tsCheck.continuityErrors} unit="次" />
        </dl>
        {reception && (
          <dl className="flex divide-x py-2 [&>div]:min-w-0 [&>div]:flex-1">
            {reception.rtpMissingPackets != null && (
              <>
                <QualityCount label="RTP 丢包" count={reception.rtpMissingPackets} unit="包" />
                <QualityCount label="FEC 恢复" count={reception.fecRecoveredPackets} unit="包" recovered unavailable="未启用" />
              </>
            )}
            <QualityCount label="内核丢包" count={reception.kernelDrops} unit="包" unavailable="暂不支持" />
          </dl>
        )}
        {reception?.rtpMissingPackets != null && (
          <p className="px-2 py-1.5 text-[11px] leading-4 text-muted-foreground">
            RTP 丢包仅统计重排和纠错后仍缺失的包。{reception.kernelDrops != null && '内核丢包仅统计媒体端口。'}
          </p>
        )}
      </div>

      <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">
        <Stat label="码率" value={`${tsCheck.bitrateKbps.toFixed(0)} kbps`} />
        <Stat label="数据包" value={tsCheck.packetCount.toLocaleString()} />
        <Stat label="扫描大小" value={formatBytes(tsCheck.bytesScanned)} />
        <Stat label="PID 数" value={String(tsCheck.pidCount)} />
      </div>

      <Separator />

      <div className="space-y-2">
        <TrackList title="视频" tracks={tsCheck.videoTracks} fallback={tsCheck.video} />
        <TrackList title="音频" tracks={tsCheck.audioTracks} fallback={tsCheck.audio} />
      </div>

      <Separator />

      <div className="space-y-1.5">
        <div className="text-xs text-muted-foreground">
          {hasAbsoluteTime
            ? '异常时刻（发生时间 / 相对录制开始，* 为估算时刻）'
            : '异常时刻（相对录制开始，* 为估算时刻）'}
        </div>
        {anomalyEvents.length > 0 ? (
          <div className="max-h-40 overflow-y-auto rounded-md border bg-muted/30 p-2">
            {anomalyEvents.map((event, index) => {
              const occurredAt = formatOccurredAt(event)
              return (
                <div
                  key={index}
                  className="flex flex-wrap items-baseline gap-x-2 gap-y-0.5 font-mono text-[11px] leading-5"
                >
                  {occurredAt && <span className="shrink-0 text-muted-foreground">{occurredAt}</span>}
                  <span className="break-all">{event.text}</span>
                </div>
              )
            })}
          </div>
        ) : (
          <div className="text-xs text-muted-foreground">无异常事件</div>
        )}
      </div>

      {lastEvent && (
        <div className="space-y-1">
          <div className="text-xs text-muted-foreground">最近事件</div>
          <div className="flex flex-wrap items-baseline gap-x-2 gap-y-0.5 rounded-md border bg-muted/30 p-2 font-mono text-[11px]">
            {lastEventOccurredAt && (
              <span className="shrink-0 text-muted-foreground">{lastEventOccurredAt}</span>
            )}
            <span className="break-all">{lastEvent.text}</span>
          </div>
        </div>
      )}
    </div>
  )
}

export default function TsCheckDialog({
  task,
  onOpenChange,
}: {
  task: RecordingTaskDto | null
  onOpenChange: (open: boolean) => void
}) {
  const tsCheck = task?.tsCheck ?? null
  const isRecording = task != null && (task.status === 'Recording' || task.status === 1)

  return (
    <Dialog open={task != null} onOpenChange={onOpenChange}>
      <DialogContent className="flex max-h-[calc(100dvh-2rem)] max-w-[calc(100vw-2rem)] flex-col overflow-hidden p-4 sm:max-w-[480px] sm:p-6">
        <DialogHeader className="shrink-0 pr-6">
          <DialogTitle>TS 检测详情</DialogTitle>
          <DialogDescription className="space-y-0.5">
            <span className="block truncate">{task?.displayName || task?.taskName || '--'}</span>
            <span className="block truncate text-xs">{task?.channelName}</span>
            {isRecording && (
              <span className="mt-1 inline-flex items-center gap-1 text-xs text-primary">
                <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-primary" />
                检测中 · 数据实时更新
              </span>
            )}
          </DialogDescription>
        </DialogHeader>

        <div className="min-h-0 overflow-y-auto overscroll-contain">
          {tsCheck ? (
            <TsCheckDetails tsCheck={tsCheck} startedAt={task?.startedAt} />
          ) : (
            <div className="text-sm text-muted-foreground">
              {isRecording ? '正在等待检测数据…' : '暂无检测数据'}
            </div>
          )}
        </div>

        <DialogFooter className="shrink-0">
          <Button variant="outline" onClick={() => onOpenChange(false)}>
            关闭
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}