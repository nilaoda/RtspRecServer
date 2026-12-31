import { formatBytes, formatDateTime, formatDuration } from '../shared/format'
import type { RecordingTaskDto, TsCheckAnomalyEvent, TsCheckSummary, TsStreamTrack } from '../../types'
import { receptionNotice, rtpLossAfterStartup, tsTrackText, tsVerdictClass, tsVerdictLabel } from './ts-display'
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
import { cn } from '@/lib/utils'

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <div className="rounded-md border bg-muted/30 px-2 py-0.5">
      <div className="text-[10px] text-muted-foreground">{label}</div>
      <div className="truncate font-mono text-xs tabular-nums">{value}</div>
    </div>
  )
}

function QualityCount({ label, count, unit, tone = 'error', unavailable = '暂无数据' }: {
  label: string
  count?: number | null
  unit: '包' | '次'
  tone?: 'error' | 'recovered'
  unavailable?: string
}) {
  const colors = {
    error: 'text-destructive',
    recovered: 'text-emerald-700 dark:text-emerald-400',
  }
  return (
    <div className="space-y-0.5 px-2">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className={cn('break-words text-sm font-medium tabular-nums',
        count == null && 'text-xs font-normal text-muted-foreground',
        count != null && count > 0 && colors[tone])}>
        {count == null ? unavailable : <>{count.toLocaleString()} <span className="text-xs font-normal">{unit}</span></>}
      </dd>
    </div>
  )
}

function TrackList({ title, tracks, fallback }: { title: string; tracks?: TsStreamTrack[]; fallback?: string }) {
  return (
    <div className="flex min-w-0 flex-wrap items-start gap-x-1.5 gap-y-1">
      <div className="shrink-0 pt-0.5 text-xs leading-4 text-muted-foreground">{title}</div>
      {tracks && tracks.length > 0 ? (
        <div className="flex min-w-0 flex-wrap gap-1.5">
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
        <div className="text-xs leading-4">{fallback || tsTrackText(tracks) || '未识别'}</div>
      )}
    </div>
  )
}

export function TsCheckDetails({ tsCheck, startedAt }: { tsCheck: TsCheckSummary; startedAt?: string | null }) {
  const reception = tsCheck.udpReception
  const signal = tsCheck.upstreamSignal
  const startupTotal = tsCheck.startupAnomalies ?? tsCheck.startupContinuityGaps ?? 0
  const startupGaps = tsCheck.startupContinuityGaps ?? 0
  const missing = reception?.rtpMissingPackets ?? 0
  const startupMissing = reception?.startupRtpMissingPackets
  const laterMissing = rtpLossAfterStartup(reception)
  const unclassified = missing > 0 && laterMissing == null
  const hasDetails = startupTotal > 0 || Boolean(startupMissing) || unclassified
  const notice = receptionNotice(tsCheck)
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
    <div className="space-y-2.5">
      <div className="flex items-center gap-2">
        <Badge variant="outline" className={cn('text-xs', tsVerdictClass(tsCheck.verdict))}>
          TS {tsVerdictLabel[tsCheck.verdict] ?? '未知'}
        </Badge>
        <span className="text-xs text-muted-foreground">
          错误 {tsCheck.errorCount} · 警告 {tsCheck.warningCount}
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
        <dl className="grid grid-cols-2 divide-x py-1.5">
          <QualityCount label="TEI 传输错误" count={tsCheck.transportErrors} unit="包" />
          <QualityCount label="CC 连续计数缺口" count={tsCheck.continuityErrors} unit="次" />
        </dl>
        {reception && (
          <dl className="flex divide-x py-1.5 [&>div]:min-w-0 [&>div]:flex-1">
            {reception.rtpMissingPackets != null && (
              <>
                <QualityCount label="RTP 丢包" count={laterMissing} unit="包" unavailable="未分段" />
                <QualityCount label="FEC 恢复" count={reception.fecRecoveredPackets} unit="包" tone="recovered" unavailable="未启用" />
              </>
            )}
            <QualityCount label="内核丢包" count={reception.kernelDrops} unit="包" unavailable="暂不支持" />
          </dl>
        )}
        {reception?.rtpMissingPackets != null && (
          <p className="px-2 py-1 text-[11px] leading-4 text-muted-foreground">
            {unclassified ? '旧任务仅记录了 RTP 丢包总数，详见接收明细。' : 'RTP 丢包只统计开录 5 秒后经重排和纠错仍缺失的包。'}
            {!!laterMissing && tsCheck.verdict === 'pass' && '丢失空包等情况可能不会触发 TS 连续性错误。'}
            {reception.kernelDrops != null && '内核丢包仅统计媒体端口。'}
          </p>
        )}
        {hasDetails && (
          <details className="px-2 pb-1 text-xs leading-5 text-muted-foreground">
            <summary className="-mx-2 cursor-pointer px-2 py-2.5 hover:text-foreground sm:py-1">{unclassified ? '接收明细' : '启动明细（前 5 秒）'}</summary>
            {startupTotal > 0 && (
              <p>启动期 TS 异常 {startupTotal} 次（CC 缺口 {startupGaps} 次）。</p>
            )}
            {unclassified && <p>全程 RTP 丢包 {missing.toLocaleString()} 包，无法确定丢包时段。</p>}
            {!!startupMissing && <p>RTP 丢包 {startupMissing.toLocaleString()} 包，已单独统计。</p>}
          </details>
        )}
      </div>

      <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">
        <Stat label="码率" value={`${tsCheck.bitrateKbps.toFixed(0)} kbps`} />
        <Stat label="数据包" value={tsCheck.packetCount.toLocaleString()} />
        <Stat label="扫描大小" value={formatBytes(tsCheck.bytesScanned)} />
        <Stat label="PID 数" value={String(tsCheck.pidCount)} />
      </div>

      <div className="flex flex-wrap items-start gap-x-4 gap-y-1.5">
        <TrackList title="视频" tracks={tsCheck.videoTracks} fallback={tsCheck.video} />
        <TrackList title="音频" tracks={tsCheck.audioTracks} fallback={tsCheck.audio} />
      </div>

      <div className="space-y-1" hidden={(hasDetails || !!notice) && anomalyEvents.length === 0}>
        <div className="text-xs text-muted-foreground">
          {hasAbsoluteTime
            ? '异常时刻（发生时间 / 相对录制开始，* 为估算时刻）'
            : '异常时刻（相对录制开始，* 为估算时刻）'}
        </div>
        {anomalyEvents.length > 0 ? (
          <div className="max-h-32 overflow-y-auto rounded-md border bg-muted/30 p-1.5">
            {anomalyEvents.map((event, index) => {
              const occurredAt = formatOccurredAt(event)
              return (
                <div
                  key={index}
                  className="flex flex-wrap items-baseline gap-x-2 gap-y-0 font-mono text-[11px] leading-4"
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
        <div className="flex flex-wrap items-baseline gap-x-2 gap-y-0 rounded-md border bg-muted/30 px-1.5 py-1 font-mono text-[11px] leading-4">
          <span className="shrink-0 font-sans text-muted-foreground">最近事件</span>
          {lastEventOccurredAt && (
            <span className="shrink-0 text-muted-foreground">{lastEventOccurredAt}</span>
          )}
          <span className="break-all">{lastEvent.text}</span>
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
      <DialogContent className="flex max-h-[calc(100dvh-2rem)] max-w-[calc(100vw-2rem)] flex-col gap-2 overflow-hidden rounded-xl p-4 sm:max-w-[560px]">
        <DialogHeader className="shrink-0 space-y-0.5 pr-6 text-left">
          <DialogTitle className="text-base">TS 检测详情</DialogTitle>
          <DialogDescription className="space-y-0">
            <span className="block truncate">{task?.displayName || task?.taskName || '--'}</span>
            <span className="flex min-w-0 items-center gap-2 text-xs">
              <span className="truncate">{task?.channelName}</span>
              {isRecording && (
                <span className="inline-flex shrink-0 items-center gap-1 text-primary">
                  <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-primary" />
                  检测中 · 数据实时更新
                </span>
              )}
            </span>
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