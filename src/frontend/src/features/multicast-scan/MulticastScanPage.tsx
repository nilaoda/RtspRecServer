import { useEffect, useMemo, useState } from 'react'
import copy from 'copy-to-clipboard'
import {
  AlertCircle,
  CheckCircle2,
  Copy,
  Info,
  Loader2,
  MonitorPlay,
  Plus,
  Radar,
  Search,
  Square,
} from 'lucide-react'
import { toast } from 'sonner'

import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Progress } from '@/components/ui/progress'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/components/ui/select'
import { Switch } from '@/components/ui/switch'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '@/components/ui/table'
import { Tabs, TabsList, TabsTrigger } from '@/components/ui/tabs'
import { useAppContext } from '../../app/context'
import {
  getMulticastScanInterfaces,
  getMulticastScanStatus,
  importChannels,
  startMulticastScan,
  stopMulticastScan,
} from '../../services/api'
import type {
  ChannelConfig,
  MulticastScanInterface,
  MulticastScanResult,
  MulticastScanSnapshot,
} from '../../types'
import { formatProbeAudioBitrate, formatProbeVideoBitrate } from '../shared/channel-probe'
import {
  ScanAddDialog,
  ScanDetailDialog,
  ScanPreviewDialog,
  ScanVerdictBadge,
} from './MulticastScanDialogs'
import {
  buildMulticastScanRequest,
  defaultMulticastScanForm,
  estimateMulticastScanTargets,
  findChannelForResult,
  formatResultTracks,
  formatScanDuration,
  resultDisplayName,
  scanStatusLabel,
  type MulticastScanFormState,
} from './lib'

type ResultFilter = 'all' | 'new' | 'existing'

const statusBadgeVariant = (snapshot: MulticastScanSnapshot | null) => {
  if (snapshot?.status === 'failed') return 'destructive' as const
  if (snapshot?.status === 'scanning') return 'default' as const
  return 'secondary' as const
}

const StatusIcon = ({ snapshot }: { snapshot: MulticastScanSnapshot | null }) => {
  if (snapshot?.status === 'scanning') {
    return <Loader2 className="h-3.5 w-3.5 animate-spin" />
  }
  if (snapshot?.status === 'completed') {
    return <CheckCircle2 className="h-3.5 w-3.5" />
  }
  if (snapshot?.status === 'failed') {
    return <AlertCircle className="h-3.5 w-3.5" />
  }
  return <Radar className="h-3.5 w-3.5" />
}

export default function MulticastScanPage() {
  const { appConfig, channels, reloadChannels } = useAppContext()
  const [form, setForm] = useState<MulticastScanFormState>(defaultMulticastScanForm)
  const [interfaces, setInterfaces] = useState<MulticastScanInterface[]>([])
  const [snapshot, setSnapshot] = useState<MulticastScanSnapshot | null>(null)
  const [starting, setStarting] = useState(false)
  const [stopping, setStopping] = useState(false)
  const [query, setQuery] = useState('')
  const [filter, setFilter] = useState<ResultFilter>('all')
  const [selectedIds, setSelectedIds] = useState<Set<string>>(() => new Set())
  const [previewResult, setPreviewResult] = useState<MulticastScanResult | null>(null)
  const [detailResult, setDetailResult] = useState<MulticastScanResult | null>(null)
  const [addResults, setAddResults] = useState<MulticastScanResult[] | null>(null)

  const request = useMemo(() => buildMulticastScanRequest(form), [form])
  const estimate = useMemo(() => estimateMulticastScanTargets(request), [request])
  const scanning = snapshot?.status === 'scanning'
  const results = useMemo(() => snapshot?.results ?? [], [snapshot?.results])

  const existingByResultId = useMemo(() => {
    const map = new Map<string, ChannelConfig>()
    for (const result of results) {
      const channel = findChannelForResult(result, channels)
      if (channel) {
        map.set(result.id, channel)
      } else if (result.existingChannelId != null) {
        // 频道列表尚未加载完成时，仍按后端扫描结果标记为已存在，避免误重复添加。
        map.set(result.id, {
          id: result.existingChannelId,
          name: result.existingChannelName?.trim() || `#${result.existingChannelId}`,
          url: result.url,
        })
      }
    }
    return map
  }, [results, channels])

  const filteredResults = useMemo(() => {
    const keyword = query.trim().toLowerCase()
    return results.filter((result) => {
      const existing = existingByResultId.has(result.id)
      if (filter === 'new' && existing) return false
      if (filter === 'existing' && !existing) return false
      if (!keyword) return true
      const haystack = [
        result.serviceName,
        result.providerName,
        result.groupAddress,
        String(result.port),
        result.url,
        result.resolution,
        ...result.videoTracks.map((track) => track.label),
        ...result.audioTracks.map((track) => track.label),
      ]
        .filter(Boolean)
        .join(' ')
        .toLowerCase()
      return haystack.includes(keyword)
    })
  }, [existingByResultId, filter, query, results])

  const selectableResults = useMemo(
    () => filteredResults.filter((result) => !existingByResultId.has(result.id)),
    [existingByResultId, filteredResults],
  )
  const selectedResults = useMemo(
    () => results.filter((result) => selectedIds.has(result.id) && !existingByResultId.has(result.id)),
    [existingByResultId, results, selectedIds],
  )
  const allSelected = selectableResults.length > 0 && selectableResults.every((result) => selectedIds.has(result.id))

  useEffect(() => {
    let active = true
    const controller = new AbortController()
    void getMulticastScanInterfaces()
      .then((list) => {
        if (active) setInterfaces(list)
      })
      .catch(() => {})
    void getMulticastScanStatus(controller.signal)
      .then((next) => {
        if (active) setSnapshot(next)
      })
      .catch(() => {})
    return () => {
      active = false
      controller.abort()
    }
  }, [])

  useEffect(() => {
    if (snapshot?.status !== 'scanning') {
      return
    }

    let active = true
    let timer: number | undefined
    const poll = async () => {
      try {
        const next = await getMulticastScanStatus()
        if (!active) return
        setSnapshot(next)
        if (next.status === 'scanning') {
          timer = window.setTimeout(poll, 500)
        }
      } catch {
        if (active) {
          timer = window.setTimeout(poll, 1000)
        }
      }
    }

    timer = window.setTimeout(poll, 300)
    return () => {
      active = false
      window.clearTimeout(timer)
    }
  }, [snapshot?.status])

  const updateForm = <K extends keyof MulticastScanFormState,>(key: K, value: MulticastScanFormState[K]) => {
    setForm((previous) => ({ ...previous, [key]: value }))
  }

  const handleStart = async () => {
    if (estimate.error) {
      toast.error(estimate.error)
      return
    }

    setStarting(true)
    try {
      const next = await startMulticastScan(request)
      setSnapshot(next)
      setSelectedIds(new Set())
      setQuery('')
      setFilter('all')
      toast.success('组播扫描已开始')
    } catch {
      // API 层已统一提示错误
    } finally {
      setStarting(false)
    }
  }

  const handleStop = async () => {
    setStopping(true)
    try {
      setSnapshot(await stopMulticastScan())
      toast.success('已请求停止扫描')
    } catch {
      // API 层已统一提示错误
    } finally {
      setStopping(false)
    }
  }

  const handleCopyUrl = async (url: string) => {
    const ok = await copy(url)
    if (ok) {
      toast.success('频道地址已复制')
    } else {
      toast.error('复制失败，请手动复制')
    }
  }

  const handleAddChannels = async (items: { name: string; url: string; group?: string | null }[]) => {
    const result = await importChannels(items)
    await reloadChannels()
    setSelectedIds(new Set())
    toast.success(`已添加 ${result.addedCount} 个频道`)
  }

  const toggleSelect = (id: string) => {
    setSelectedIds((previous) => {
      const next = new Set(previous)
      if (next.has(id)) {
        next.delete(id)
      } else {
        next.add(id)
      }
      return next
    })
  }

  const toggleSelectAll = () => {
    setSelectedIds((previous) => {
      const next = new Set(previous)
      if (allSelected) {
        selectableResults.forEach((result) => next.delete(result.id))
      } else {
        selectableResults.forEach((result) => next.add(result.id))
      }
      return next
    })
  }

  const openPreview = (result: MulticastScanResult) => {
    setDetailResult(null)
    setPreviewResult(result)
  }

  const openAdd = (result: MulticastScanResult) => {
    setDetailResult(null)
    setAddResults([result])
  }

  const detailExistingChannel = detailResult
    ? existingByResultId.get(detailResult.id) ?? null
    : null
  const emptyText = scanning
    ? '正在扫描，发现组播流后会实时显示'
    : snapshot?.status === 'failed'
      ? '扫描失败，请检查配置或网络'
      : snapshot?.status === 'completed' || snapshot?.status === 'stopped'
        ? '未发现可识别的 MPEG-TS 组播流'
        : '配置扫描范围后开始扫描'
  const scanButtonLabel = starting
    ? '正在启动…'
    : snapshot?.status === 'completed' || snapshot?.status === 'stopped' || snapshot?.status === 'failed'
      ? '重新扫描'
      : '开始扫描'

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-semibold tracking-tight">
            <Radar className="h-5 w-5 text-primary" />
            组播扫描
          </h1>
          <p className="mt-1 text-sm text-muted-foreground">
            按地址模板或范围探测组播流，识别服务名、编码、分辨率与码率，并可直接预览或添加为频道。
          </p>
        </div>
        <Badge variant={statusBadgeVariant(snapshot)} className="gap-1.5">
          <StatusIcon snapshot={snapshot} />
          {scanStatusLabel(snapshot)}
        </Badge>
      </div>

      <Card>
        <CardHeader className="pb-3">
          <CardTitle className="text-base">扫描配置</CardTitle>
          <CardDescription>
            支持第三、第四段地址范围，例如 239.1.{'{1-254}'}.1 或 239.1.1.{'{1-254}'}；端口支持逗号列表和范围。
          </CardDescription>
        </CardHeader>
        <CardContent className="space-y-4">
          <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
            <div className="space-y-1.5 sm:col-span-2">
              <label htmlFor="scan-local-address" className="text-xs font-medium text-muted-foreground">
                网卡 / 源地址
              </label>
              <Select
                value={form.localAddress || '__default__'}
                onValueChange={(value) => updateForm('localAddress', value === '__default__' ? '' : value)}
                disabled={scanning}
              >
                <SelectTrigger id="scan-local-address">
                  <SelectValue placeholder="默认路由（不指定）" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="__default__">默认路由（不指定）</SelectItem>
                  {interfaces.map((item) => (
                    <SelectItem key={item.address} value={item.address}>
                      {item.name} · {item.address}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
              <p className="text-[11px] text-muted-foreground">
                多网卡环境建议选择接收组播的网卡地址，会写入频道地址的 localaddr 参数。
              </p>
            </div>

            <div className="space-y-1.5 sm:col-span-2">
              <div className="text-xs font-medium text-muted-foreground">地址模式</div>
              <Tabs
                value={form.addressMode}
                onValueChange={(value) => updateForm('addressMode', value as MulticastScanFormState['addressMode'])}
              >
                <TabsList className="grid w-full grid-cols-2">
                  <TabsTrigger value="template" disabled={scanning}>地址模板</TabsTrigger>
                  <TabsTrigger value="range" disabled={scanning}>地址范围</TabsTrigger>
                </TabsList>
              </Tabs>
            </div>

            {form.addressMode === 'template' ? (
              <div className="space-y-1.5 sm:col-span-2">
                <label htmlFor="scan-address-template" className="text-xs font-medium text-muted-foreground">
                  地址模板
                </label>
                <Input
                  id="scan-address-template"
                  value={form.addressTemplate}
                  onChange={(event) => updateForm('addressTemplate', event.target.value)}
                  placeholder="239.1.{1-254}.1"
                  className="font-mono"
                  disabled={scanning}
                />
                <p className="text-[11px] text-muted-foreground">
                  前两段固定为组播地址，后两段支持固定值或 {'{起始-结束}'} 范围。
                </p>
              </div>
            ) : (
              <>
                <div className="space-y-1.5">
                  <label htmlFor="scan-start-address" className="text-xs font-medium text-muted-foreground">
                    起始地址
                  </label>
                  <Input
                    id="scan-start-address"
                    value={form.startAddress}
                    onChange={(event) => updateForm('startAddress', event.target.value)}
                    placeholder="239.1.1.1"
                    className="font-mono"
                    disabled={scanning}
                  />
                </div>
                <div className="space-y-1.5">
                  <label htmlFor="scan-end-address" className="text-xs font-medium text-muted-foreground">
                    结束地址
                  </label>
                  <Input
                    id="scan-end-address"
                    value={form.endAddress}
                    onChange={(event) => updateForm('endAddress', event.target.value)}
                    placeholder="239.1.1.254"
                    className="font-mono"
                    disabled={scanning}
                  />
                </div>
              </>
            )}

            <div className="space-y-1.5 sm:col-span-2">
              <label htmlFor="scan-ports" className="text-xs font-medium text-muted-foreground">
                端口
              </label>
              <Input
                id="scan-ports"
                value={form.ports}
                onChange={(event) => updateForm('ports', event.target.value)}
                placeholder="5000 或 5000,5140,8000-8010"
                className="font-mono"
                disabled={scanning}
              />
              <p className="text-[11px] text-muted-foreground">
                支持单个端口、逗号分隔列表和端口范围，最多 32 个端口。
              </p>
            </div>

            <div className="space-y-1.5">
              <label htmlFor="scan-duration" className="text-xs font-medium text-muted-foreground">
                采样时长
              </label>
              <Select
                value={String(form.durationSeconds)}
                onValueChange={(value) => updateForm('durationSeconds', Number(value))}
                disabled={scanning}
              >
                <SelectTrigger id="scan-duration">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {[1, 2, 3, 5, 10].map((seconds) => (
                    <SelectItem key={seconds} value={String(seconds)}>
                      {seconds} 秒
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </div>

            <div className="space-y-1.5">
              <label htmlFor="scan-concurrency" className="text-xs font-medium text-muted-foreground">
                并发数
              </label>
              <Select
                value={String(form.concurrency)}
                onValueChange={(value) => updateForm('concurrency', Number(value))}
                disabled={scanning}
              >
                <SelectTrigger id="scan-concurrency">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {[1, 2, 4, 8, 12, 16].map((count) => (
                    <SelectItem key={count} value={String(count)}>
                      {count}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </div>

            <div className="flex items-center justify-between gap-3 rounded-md border px-3 py-2 sm:col-span-2">
              <div className="min-w-0">
                <div className="text-sm font-medium">跳过已存在频道</div>
                <div className="text-[11px] text-muted-foreground">
                  相同组播地址和端口的频道不再重复探测
                </div>
              </div>
              <Switch
                checked={form.skipExisting}
                onCheckedChange={(checked) => updateForm('skipExisting', checked)}
                disabled={scanning}
                aria-label="跳过已存在频道"
              />
            </div>
          </div>

          <div className="flex flex-wrap items-center justify-between gap-3 border-t pt-3">
            <div className={estimate.error ? 'text-xs text-destructive' : 'text-xs text-muted-foreground'}>
              {estimate.error
                ? estimate.error
                : `预计 ${estimate.count} 个目标，约 ${formatScanDuration(estimate.seconds)}（${form.durationSeconds} 秒/目标，并发 ${form.concurrency}）`}
            </div>
            <div className="flex items-center gap-2">
              {scanning ? (
                <Button
                  type="button"
                  variant="destructive"
                  onClick={() => void handleStop()}
                  disabled={stopping || snapshot?.stopping}
                >
                  {stopping || snapshot?.stopping ? (
                    <Loader2 className="mr-1.5 h-4 w-4 animate-spin" />
                  ) : (
                    <Square className="mr-1.5 h-4 w-4" />
                  )}
                  {stopping || snapshot?.stopping ? '正在停止…' : '停止扫描'}
                </Button>
              ) : (
                <Button
                  type="button"
                  onClick={() => void handleStart()}
                  disabled={starting || Boolean(estimate.error)}
                >
                  {starting ? <Loader2 className="mr-1.5 h-4 w-4 animate-spin" /> : <Radar className="mr-1.5 h-4 w-4" />}
                  {scanButtonLabel}
                </Button>
              )}
            </div>
          </div>
        </CardContent>
      </Card>

      {snapshot && snapshot.status !== 'idle' && (
        <Card>
          <CardContent className="space-y-3 p-4">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex items-center gap-2">
                <Badge variant={statusBadgeVariant(snapshot)} className="gap-1.5">
                  <StatusIcon snapshot={snapshot} />
                  {scanStatusLabel(snapshot)}
                </Badge>
                <span className="text-sm text-muted-foreground">
                  已完成 {snapshot.completedTargets}/{snapshot.totalTargets}
                </span>
              </div>
              <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs text-muted-foreground">
                <span>发现 <strong className="text-foreground">{snapshot.foundCount}</strong></span>
                <span>跳过已存在 {snapshot.skippedExisting}</span>
                {snapshot.activeTargets > 0 && <span>进行中 {snapshot.activeTargets}</span>}
                <span>耗时 {snapshot.elapsedSeconds.toFixed(1)} 秒</span>
              </div>
            </div>
            <Progress
              value={snapshot.totalTargets > 0 ? (snapshot.completedTargets / snapshot.totalTargets) * 100 : 0}
              aria-label="组播扫描进度"
            />
            {snapshot.errorMessage && (
              <p role="alert" className="text-sm text-destructive">{snapshot.errorMessage}</p>
            )}
          </CardContent>
        </Card>
      )}

      <Card>
        <CardHeader className="gap-3 pb-3">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div className="flex items-center gap-2">
              <CardTitle className="text-base">扫描结果</CardTitle>
              <Badge variant="secondary">{filteredResults.length}/{results.length}</Badge>
            </div>
            <div className="flex flex-wrap items-center gap-2">
              <div className="relative">
                <Search className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted-foreground" />
                <Input
                  value={query}
                  onChange={(event) => setQuery(event.target.value)}
                  placeholder="搜索服务名、地址或编码"
                  className="h-8 w-48 pl-8 text-xs"
                  aria-label="搜索扫描结果"
                />
              </div>
              <Select value={filter} onValueChange={(value) => setFilter(value as ResultFilter)}>
                <SelectTrigger className="h-8 w-28 text-xs" aria-label="筛选扫描结果">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="all">全部结果</SelectItem>
                  <SelectItem value="new">未添加</SelectItem>
                  <SelectItem value="existing">已存在</SelectItem>
                </SelectContent>
              </Select>
              <Button
                type="button"
                size="sm"
                variant="outline"
                onClick={() => setAddResults(selectedResults)}
                disabled={selectedResults.length === 0}
              >
                <Plus className="mr-1 h-3.5 w-3.5" />
                添加所选{selectedResults.length > 0 ? ` (${selectedResults.length})` : ''}
              </Button>
            </div>
          </div>
        </CardHeader>
        <CardContent className="p-0">
          {filteredResults.length === 0 ? (
            <div className="flex flex-col items-center justify-center gap-2 px-4 py-12 text-center text-sm text-muted-foreground">
              {results.length > 0 ? <Search className="h-6 w-6 opacity-50" /> : <Radar className="h-6 w-6 opacity-50" />}
              <span>{results.length > 0 ? '没有匹配的结果' : emptyText}</span>
            </div>
          ) : (
            <>
              <div className="hidden overflow-x-auto md:block">
                <Table>
                  <TableHeader>
                    <TableRow>
                      <TableHead className="w-8">
                        <input
                          type="checkbox"
                          className="h-4 w-4 accent-primary"
                          checked={allSelected}
                          onChange={toggleSelectAll}
                          disabled={selectableResults.length === 0}
                          aria-label="选择全部未添加结果"
                        />
                      </TableHead>
                      <TableHead className="min-w-[180px]">频道 / 服务</TableHead>
                      <TableHead className="min-w-[170px]">组播地址</TableHead>
                      <TableHead className="min-w-[150px]">编码</TableHead>
                      <TableHead className="min-w-[110px]">分辨率</TableHead>
                      <TableHead className="min-w-[120px]">码率</TableHead>
                      <TableHead className="min-w-[110px]">TS 检测</TableHead>
                      <TableHead className="min-w-[150px] text-right">操作</TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {filteredResults.map((result) => {
                      const existing = existingByResultId.get(result.id)
                      const selectable = !existing
                      return (
                        <TableRow key={result.id}>
                          <TableCell>
                            <input
                              type="checkbox"
                              className="h-4 w-4 accent-primary"
                              checked={selectable && selectedIds.has(result.id)}
                              onChange={() => toggleSelect(result.id)}
                              disabled={!selectable}
                              aria-label={`选择 ${resultDisplayName(result)}`}
                            />
                          </TableCell>
                          <TableCell>
                            <div className="flex items-center gap-1.5">
                              <span className="font-medium">{resultDisplayName(result)}</span>
                              {existing && (
                                <Badge variant="secondary" className="px-1.5 py-0 text-[10px]">已存在</Badge>
                              )}
                            </div>
                            <div className="text-xs text-muted-foreground">
                              {[result.providerName, result.programNumber != null ? `节目 ${result.programNumber}` : null]
                                .filter(Boolean)
                                .join(' · ') || '未识别服务信息'}
                            </div>
                          </TableCell>
                          <TableCell>
                            <div className="flex items-center gap-1.5">
                              <ChannelProtocolBadge url={result.url} />
                              <span className="font-mono text-xs">{result.groupAddress}:{result.port}</span>
                            </div>
                            <button
                              type="button"
                              onClick={() => void handleCopyUrl(result.url)}
                              className="mt-1 inline-flex items-center gap-1 text-[11px] text-muted-foreground hover:text-foreground"
                            >
                              <Copy className="h-3 w-3" />
                              复制地址
                            </button>
                          </TableCell>
                          <TableCell>
                            <div className="text-xs">
                              <span className="text-muted-foreground">视频 </span>
                              {formatResultTracks(result.videoTracks)}
                            </div>
                            <div className="text-xs">
                              <span className="text-muted-foreground">音频 </span>
                              {formatResultTracks(result.audioTracks)}
                            </div>
                          </TableCell>
                          <TableCell className="whitespace-nowrap text-xs">
                            {result.resolution || '—'}
                          </TableCell>
                          <TableCell className="whitespace-nowrap text-xs">
                            <div>视频 {formatProbeVideoBitrate(result.videoBitrateKbps)}</div>
                            <div>音频 {formatProbeAudioBitrate(result.audioBitrateKbps)}</div>
                          </TableCell>
                          <TableCell className="whitespace-nowrap">
                            <ScanVerdictBadge verdict={result.tsVerdict} />
                            <div className="mt-1 text-[11px] text-muted-foreground">
                              错误 {result.errorCount} · 警告 {result.warningCount}
                            </div>
                          </TableCell>
                          <TableCell>
                            <div className="flex justify-end gap-1">
                              <Button
                                type="button"
                                size="icon"
                                variant="ghost"
                                className="h-8 w-8"
                                onClick={() => setPreviewResult(result)}
                                title="内置播放器预览"
                                aria-label="内置播放器预览"
                              >
                                <MonitorPlay className="h-4 w-4" />
                              </Button>
                              <Button
                                type="button"
                                size="icon"
                                variant="ghost"
                                className="h-8 w-8"
                                onClick={() => setDetailResult(result)}
                                title="查看详情"
                                aria-label="查看详情"
                              >
                                <Info className="h-4 w-4" />
                              </Button>
                              {existing ? (
                                <Button type="button" size="sm" variant="outline" className="h-8" disabled>
                                  已添加
                                </Button>
                              ) : (
                                <Button
                                  type="button"
                                  size="sm"
                                  variant="outline"
                                  className="h-8"
                                  onClick={() => setAddResults([result])}
                                >
                                  <Plus className="mr-1 h-3.5 w-3.5" />
                                  添加
                                </Button>
                              )}
                            </div>
                          </TableCell>
                        </TableRow>
                      )
                    })}
                  </TableBody>
                </Table>
              </div>

              <div className="space-y-2 p-3 md:hidden">
                {filteredResults.map((result) => {
                  const existing = existingByResultId.get(result.id)
                  const selectable = !existing
                  return (
                    <div key={result.id} className="rounded-lg border p-3">
                      <div className="flex items-start gap-2">
                        <input
                          type="checkbox"
                          className="mt-1 h-4 w-4 accent-primary"
                          checked={selectable && selectedIds.has(result.id)}
                          onChange={() => toggleSelect(result.id)}
                          disabled={!selectable}
                          aria-label={`选择 ${resultDisplayName(result)}`}
                        />
                        <div className="min-w-0 flex-1">
                          <div className="flex flex-wrap items-center gap-1.5">
                            <span className="font-medium">{resultDisplayName(result)}</span>
                            {existing && (
                              <Badge variant="secondary" className="px-1.5 py-0 text-[10px]">已存在</Badge>
                            )}
                          </div>
                          <div className="mt-0.5 text-xs text-muted-foreground">
                            {[result.providerName, result.programNumber != null ? `节目 ${result.programNumber}` : null]
                              .filter(Boolean)
                              .join(' · ') || '未识别服务信息'}
                          </div>
                          <div className="mt-1.5 flex flex-wrap items-center gap-1.5">
                            <ChannelProtocolBadge url={result.url} />
                            <span className="font-mono text-xs">{result.groupAddress}:{result.port}</span>
                          </div>
                          <div className="mt-1.5 space-y-0.5 text-xs">
                            <div>视频 {formatResultTracks(result.videoTracks)}</div>
                            <div>音频 {formatResultTracks(result.audioTracks)}</div>
                            <div className="text-muted-foreground">
                              {[result.resolution, `视频 ${formatProbeVideoBitrate(result.videoBitrateKbps)}`, `音频 ${formatProbeAudioBitrate(result.audioBitrateKbps)}`]
                                .filter(Boolean)
                                .join(' · ')}
                            </div>
                          </div>
                          <div className="mt-1.5 flex flex-wrap items-center gap-2">
                            <ScanVerdictBadge verdict={result.tsVerdict} />
                            <span className="text-[11px] text-muted-foreground">
                              错误 {result.errorCount} · 警告 {result.warningCount}
                            </span>
                          </div>
                          <div className="mt-2 flex flex-wrap gap-1.5">
                            <Button type="button" size="sm" variant="outline" className="h-8" onClick={() => setPreviewResult(result)}>
                              <MonitorPlay className="mr-1 h-3.5 w-3.5" />
                              预览
                            </Button>
                            <Button type="button" size="sm" variant="outline" className="h-8" onClick={() => setDetailResult(result)}>
                              <Info className="mr-1 h-3.5 w-3.5" />
                              详情
                            </Button>
                            {existing ? (
                              <Button type="button" size="sm" variant="outline" className="h-8" disabled>已添加</Button>
                            ) : (
                              <Button type="button" size="sm" variant="outline" className="h-8" onClick={() => setAddResults([result])}>
                                <Plus className="mr-1 h-3.5 w-3.5" />
                                添加
                              </Button>
                            )}
                          </div>
                        </div>
                      </div>
                    </div>
                  )
                })}
              </div>
            </>
          )}
        </CardContent>
      </Card>

      <ScanPreviewDialog
        result={previewResult}
        scanId={snapshot?.scanId ?? null}
        signingEnabled={appConfig?.useAuth === true}
        onClose={() => setPreviewResult(null)}
      />
      <ScanDetailDialog
        result={detailResult}
        existingChannel={detailExistingChannel}
        onPreview={openPreview}
        onAdd={openAdd}
        onClose={() => setDetailResult(null)}
      />
      <ScanAddDialog
        results={addResults}
        onClose={() => setAddResults(null)}
        onSubmit={handleAddChannels}
      />
    </div>
  )
}
