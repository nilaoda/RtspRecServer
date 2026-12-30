import { useEffect, useState, type ReactNode } from 'react'
import copy from 'copy-to-clipboard'
import { Copy, MonitorPlay, Plus, RadioTower } from 'lucide-react'
import { toast } from 'sonner'

import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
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
import { Input } from '@/components/ui/input'
import type { ChannelConfig, MulticastScanResult } from '../../types'
import ChannelPlayer from '../player/ChannelPlayer'
import {
  formatProbeAudioBitrate,
  formatProbeVideoBitrate,
} from '../shared/channel-probe'
import { formatDateTime } from '../shared/format'
import { formatResultTracks, resultDisplayName, resultToProbe } from './lib'

const verdictLabels: Record<MulticastScanResult['tsVerdict'], string> = {
  pass: '通过',
  warning: '警告',
  error: '错误',
  incomplete: '不完整',
  unknown: '未知',
}

const verdictStyles: Record<MulticastScanResult['tsVerdict'], string> = {
  pass: 'border-emerald-500/30 bg-emerald-500/10 text-emerald-600 dark:text-emerald-400',
  warning: 'border-amber-500/30 bg-amber-500/10 text-amber-600 dark:text-amber-400',
  error: 'border-red-500/30 bg-red-500/10 text-red-600 dark:text-red-400',
  incomplete: 'border-slate-500/30 bg-slate-500/10 text-slate-600 dark:text-slate-400',
  unknown: 'border-border bg-muted text-muted-foreground',
}

export function ScanVerdictBadge({ verdict }: { verdict: MulticastScanResult['tsVerdict'] }) {
  return (
    <Badge variant="outline" className={verdictStyles[verdict]}>
      {verdictLabels[verdict]}
    </Badge>
  )
}

function DetailItem({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="space-y-1">
      <div className="text-xs text-muted-foreground">{label}</div>
      <div className="break-words text-sm">{children}</div>
    </div>
  )
}

export function ScanPreviewDialog({
  result,
  scanId,
  signingEnabled,
  onClose,
}: {
  result: MulticastScanResult | null
  scanId: string | null
  signingEnabled: boolean
  onClose: () => void
}) {
  if (!result || !scanId) {
    return null
  }

  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent
        data-player-preview-dialog
        className="grid-cols-1 max-h-[calc(100dvh-1.5rem)] max-w-[calc(100vw-1.5rem)] gap-3 overflow-y-auto overflow-x-hidden p-3 sm:max-w-[min(1180px,calc(100vw-2rem))] sm:p-5"
      >
        <DialogHeader className="min-w-0 pr-6">
          <DialogTitle className="flex items-center gap-2 text-base">
            <MonitorPlay className="h-4 w-4" />
            内置播放器预览
          </DialogTitle>
          <DialogDescription className="min-w-0 truncate">
            {resultDisplayName(result)} · {result.groupAddress}:{result.port}
          </DialogDescription>
        </DialogHeader>
        <div data-player-preview-body className="flex aspect-video max-h-[calc(100dvh-9rem)] w-full min-w-0">
          <ChannelPlayer
            key={`${scanId}:${result.id}`}
            channel={{
              id: -1,
              name: resultDisplayName(result),
              url: result.url,
              group: result.providerName ?? undefined,
            }}
            playPath={`/api/multicast-scan/${scanId}/results/${encodeURIComponent(result.id)}/play.ts`}
            probe={resultToProbe(result)}
            program={null}
            signingEnabled={signingEnabled}
          />
        </div>
      </DialogContent>
    </Dialog>
  )
}

export function ScanDetailDialog({
  result,
  existingChannel,
  onPreview,
  onAdd,
  onClose,
}: {
  result: MulticastScanResult | null
  existingChannel: ChannelConfig | null
  onPreview: (result: MulticastScanResult) => void
  onAdd: (result: MulticastScanResult) => void
  onClose: () => void
}) {
  const handleCopy = async () => {
    if (!result) return
    const ok = await copy(result.url)
    if (ok) {
      toast.success('频道地址已复制')
    } else {
      toast.error('复制失败，请手动复制')
    }
  }

  if (!result) {
    return null
  }

  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-[640px]">
        <DialogHeader className="pr-6">
          <DialogTitle className="flex items-center gap-2 text-base">
            <RadioTower className="h-4 w-4" />
            扫描结果详情
          </DialogTitle>
          <DialogDescription className="break-all">{resultDisplayName(result)}</DialogDescription>
        </DialogHeader>

        <div className="grid gap-4 sm:grid-cols-2">
          <DetailItem label="组播地址">
            <div className="flex flex-wrap items-center gap-2">
              <ChannelProtocolBadge url={result.url} />
              <span className="font-mono">{result.groupAddress}:{result.port}</span>
            </div>
          </DetailItem>
          <DetailItem label="服务信息">
            <div>{result.serviceName || '未识别服务名'}</div>
            <div className="text-xs text-muted-foreground">
              {[result.providerName, result.programNumber != null ? `节目 ${result.programNumber}` : null]
                .filter(Boolean)
                .join(' · ') || '未识别提供商与节目号'}
            </div>
          </DetailItem>
          <div className="sm:col-span-2">
            <DetailItem label="频道地址">
              <div className="flex items-start gap-2">
                <code className="min-w-0 flex-1 break-all rounded bg-muted px-2 py-1 font-mono text-xs">
                  {result.url}
                </code>
                <Button type="button" variant="outline" size="sm" className="shrink-0" onClick={() => void handleCopy()}>
                  <Copy className="mr-1 h-3.5 w-3.5" />
                  复制
                </Button>
              </div>
            </DetailItem>
          </div>
          <DetailItem label="视频编码">
            {formatResultTracks(result.videoTracks)}
            {result.videoTracks.length > 0 && (
              <div className="text-xs text-muted-foreground">
                {result.videoTracks.map((track) => `PID 0x${track.pid.toString(16).toUpperCase().padStart(4, '0')}`).join(' · ')}
              </div>
            )}
          </DetailItem>
          <DetailItem label="音频编码">
            {formatResultTracks(result.audioTracks)}
            {result.audioTracks.length > 0 && (
              <div className="text-xs text-muted-foreground">
                {result.audioTracks.map((track) => `PID 0x${track.pid.toString(16).toUpperCase().padStart(4, '0')}`).join(' · ')}
              </div>
            )}
          </DetailItem>
          <DetailItem label="分辨率 / 扫描">
            {result.resolution || '未识别'}
          </DetailItem>
          <DetailItem label="码率">
            <div>视频 {formatProbeVideoBitrate(result.videoBitrateKbps)}</div>
            <div>音频 {formatProbeAudioBitrate(result.audioBitrateKbps)}</div>
            <div className="text-xs text-muted-foreground">总码率 {formatProbeVideoBitrate(result.bitrateKbps)}</div>
          </DetailItem>
          <DetailItem label="TS 检测">
            <div className="flex flex-wrap items-center gap-2">
              <ScanVerdictBadge verdict={result.tsVerdict} />
              <span className="text-xs text-muted-foreground">
                错误 {result.errorCount} · 警告 {result.warningCount}
              </span>
            </div>
            <div className="mt-1 text-xs text-muted-foreground">
              包数 {result.packetCount} · 采样 {result.elapsedSeconds.toFixed(1)} 秒
            </div>
          </DetailItem>
          <DetailItem label="发现时间">
            {formatDateTime(new Date(result.foundAt))}
          </DetailItem>
          {existingChannel && (
            <div className="sm:col-span-2">
              <DetailItem label="已存在频道">
                #{existingChannel.id} · {existingChannel.name}
                {existingChannel.group ? ` · ${existingChannel.group}` : ''}
              </DetailItem>
            </div>
          )}
        </div>

        <DialogFooter className="gap-2 sm:gap-0">
          <Button type="button" variant="outline" onClick={onClose}>关闭</Button>
          <Button type="button" variant="outline" onClick={() => onPreview(result)}>
            <MonitorPlay className="mr-1.5 h-4 w-4" />
            预览
          </Button>
          {existingChannel ? (
            <Badge variant="secondary" className="self-center">已添加为频道 #{existingChannel.id}</Badge>
          ) : (
            <Button type="button" onClick={() => onAdd(result)}>
              <Plus className="mr-1.5 h-4 w-4" />
              添加频道
            </Button>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

export function ScanAddDialog({
  results,
  defaultGroup = '组播扫描',
  onClose,
  onSubmit,
}: {
  results: MulticastScanResult[] | null
  defaultGroup?: string
  onClose: () => void
  onSubmit: (items: { name: string; url: string; group?: string | null }[]) => Promise<void>
}) {
  const [group, setGroup] = useState(defaultGroup)
  const [names, setNames] = useState<Record<string, string>>({})
  const [pending, setPending] = useState(false)

  useEffect(() => {
    if (!results) return
    setGroup(defaultGroup)
    setNames(Object.fromEntries(results.map((result) => [result.id, resultDisplayName(result)])))
  }, [results, defaultGroup])

  const submit = async () => {
    if (!results || results.length === 0) return
    const items = results.map((result) => ({
      name: (names[result.id] ?? '').trim() || resultDisplayName(result),
      url: result.url,
      group: group.trim() || null,
    }))
    if (items.some((item) => !item.name)) {
      toast.error('请输入频道名称')
      return
    }

    setPending(true)
    try {
      await onSubmit(items)
      onClose()
    } catch (error) {
      toast.error(error instanceof Error ? error.message : '添加频道失败')
    } finally {
      setPending(false)
    }
  }

  if (!results || results.length === 0) {
    return null
  }

  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent className="flex max-h-[calc(100dvh-2rem)] max-w-[calc(100vw-2rem)] flex-col overflow-hidden sm:max-w-[560px]">
        <DialogHeader className="shrink-0 pr-6">
          <DialogTitle>添加频道</DialogTitle>
          <DialogDescription>
            将 {results.length} 个组播流添加到频道配置，可修改名称和分组。
          </DialogDescription>
        </DialogHeader>

        <div className="min-h-0 space-y-3 overflow-y-auto">
          <div className="space-y-1.5">
            <label htmlFor="scan-add-group" className="text-xs font-medium text-muted-foreground">分组</label>
            <Input
              id="scan-add-group"
              value={group}
              onChange={(event) => setGroup(event.target.value)}
              placeholder="组播扫描"
            />
          </div>
          <div className="space-y-2">
            {results.map((result) => (
              <div key={result.id} className="space-y-1.5 rounded-md border p-2.5">
                <div className="flex flex-wrap items-center gap-2">
                  <ChannelProtocolBadge url={result.url} />
                  <span className="font-mono text-xs text-muted-foreground">
                    {result.groupAddress}:{result.port}
                  </span>
                </div>
                <Input
                  value={names[result.id] ?? ''}
                  onChange={(event) => setNames((previous) => ({ ...previous, [result.id]: event.target.value }))}
                  placeholder={resultDisplayName(result)}
                  aria-label={`${result.groupAddress}:${result.port} 频道名称`}
                />
                <div className="break-all font-mono text-[11px] text-muted-foreground">{result.url}</div>
              </div>
            ))}
          </div>
        </div>

        <DialogFooter className="shrink-0 gap-2 sm:gap-0">
          <Button type="button" variant="outline" onClick={onClose} disabled={pending}>取消</Button>
          <Button type="button" onClick={() => void submit()} disabled={pending}>
            {pending ? '添加中…' : `添加 ${results.length} 个频道`}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}
