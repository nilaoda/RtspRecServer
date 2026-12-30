import { useEffect, useMemo, useState } from 'react'
import { Check, ChevronsUpDown, Pencil, Plus, RefreshCw, Sparkles, Trash2 } from 'lucide-react'

import { useAppContext } from '../../app/context'
import { getEpgChannels } from '../../services/api'
import type { AutoRecRule, AutoRecUpsertPayload, ChannelConfig, ChannelProbeResult } from '../../types'
import ChannelLogo from '../shared/ChannelLogo'
import { formatChannelCodecSummaryLines } from '../shared/channel-probe'
import PageHeader from '../shared/PageHeader'
import type { EpgChannel } from '../epg/types/epg'
import { formatDateTime } from '../shared/format'
import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
import { cn } from '@/lib/utils'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Card, CardContent } from '@/components/ui/card'
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/components/ui/alert-dialog'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Input } from '@/components/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { Switch } from '@/components/ui/switch'
import {
  Command,
  CommandEmpty,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
} from '@/components/ui/command'

type BindingDraft = {
  epgChannelId: string
  channelIds: number[]
}

const splitKeywords = (value: string) =>
  value
    .split(/[,，\n]/)
    .map((item) => item.trim())
    .filter((item, index, all) => item.length > 0 && all.indexOf(item) === index)

const toPayload = (rule: AutoRecRule, enabled = rule.enabled): AutoRecUpsertPayload => ({
  name: rule.name,
  keywords: rule.keywords,
  bindings: rule.bindings,
  preOffsetMinutes: rule.preOffsetMinutes,
  postOffsetMinutes: rule.postOffsetMinutes,
  enabled,
})

const sourceNames = (ids: number[], channels: ChannelConfig[]) =>
  ids
    .map((id) => channels.find((channel) => channel.id === id)?.name ?? `#${id}`)
    .join('、')

function RuleDialog({
  open,
  onOpenChange,
  editing,
  epgChannels,
  channels,
  channelProfiles,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  editing: AutoRecRule | null
  epgChannels: EpgChannel[]
  channels: ChannelConfig[]
  channelProfiles: Record<number, ChannelProbeResult>
}) {
  const { createAutoRecRule, updateAutoRecRule } = useAppContext()
  const [name, setName] = useState('')
  const [keywords, setKeywords] = useState('')
  const [preOffset, setPreOffset] = useState('0')
  const [postOffset, setPostOffset] = useState('0')
  const [enabled, setEnabled] = useState(true)
  const [bindings, setBindings] = useState<BindingDraft[]>([])
  const [epgPickerIndex, setEpgPickerIndex] = useState<number | null>(null)
  const [sourcePickerIndex, setSourcePickerIndex] = useState<number | null>(null)
  const [error, setError] = useState('')
  const [saving, setSaving] = useState(false)

  const channelGroups = useMemo(() => {
    const groups = new Map<string, ChannelConfig[]>()
    for (const channel of channels) {
      const group = channel.group?.trim() || '未分组'
      const items = groups.get(group)
      if (items) {
        items.push(channel)
      } else {
        groups.set(group, [channel])
      }
    }
    return [...groups.entries()].sort(([left], [right]) => {
      if (left === '未分组') return 1
      if (right === '未分组') return -1
      return left.localeCompare(right, 'zh-CN')
    })
  }, [channels])

  useEffect(() => {
    if (!open) return
    setName(editing?.name ?? '')
    setKeywords(editing?.keywords.join(', ') ?? '')
    setPreOffset(String(editing?.preOffsetMinutes ?? 0))
    setPostOffset(String(editing?.postOffsetMinutes ?? 0))
    setEnabled(editing?.enabled ?? true)
    setBindings(
      editing?.bindings.map((binding) => ({
        epgChannelId: binding.epgChannelId,
        channelIds: [...binding.channelIds],
      })) ?? [],
    )
    setEpgPickerIndex(null)
    setSourcePickerIndex(null)
    setError('')
  }, [editing, open])

  const usedEpgIds = new Set(bindings.map((binding) => binding.epgChannelId))

  const addBinding = () => {
    const next = epgChannels.find((channel) => !usedEpgIds.has(channel.id))
    if (!next) return
    setBindings((current) => [...current, { epgChannelId: next.id, channelIds: [] }])
  }

  const updateBinding = (index: number, patch: Partial<BindingDraft>) => {
    setBindings((current) => current.map((binding, i) => (i === index ? { ...binding, ...patch } : binding)))
  }

  const toggleSource = (index: number, channelId: number) => {
    setBindings((current) =>
      current.map((binding, i) => {
        if (i !== index) return binding
        const selected = binding.channelIds.includes(channelId)
        return {
          ...binding,
          channelIds: selected
            ? binding.channelIds.filter((id) => id !== channelId)
            : [...binding.channelIds, channelId],
        }
      }),
    )
  }

  const submit = async () => {
    const normalizedKeywords = splitKeywords(keywords)
    if (!name.trim()) return setError('请填写规则名称')
    if (normalizedKeywords.length === 0) return setError('请至少填写一个关键词')
    if (bindings.length === 0) return setError('请至少绑定一个 EPG 频道')
    if (bindings.some((binding) => binding.channelIds.length === 0)) {
      return setError('每个 EPG 频道至少选择一个录制源')
    }

    const payload: AutoRecUpsertPayload = {
      name: name.trim(),
      keywords: normalizedKeywords,
      bindings: bindings.map((binding) => {
        const epgChannel = epgChannels.find((channel) => channel.id === binding.epgChannelId)
        return {
          epgChannelId: binding.epgChannelId,
          epgChannelName: epgChannel?.name ?? '',
          channelIds: binding.channelIds,
        }
      }),
      preOffsetMinutes: Math.max(0, Math.min(1440, Number(preOffset) || 0)),
      postOffsetMinutes: Math.max(0, Math.min(1440, Number(postOffset) || 0)),
      enabled,
    }

    setSaving(true)
    setError('')
    try {
      if (editing) {
        await updateAutoRecRule(editing.id, payload)
      } else {
        await createAutoRecRule(payload)
      }
      onOpenChange(false)
    } catch {
      setError('保存失败，请检查配置')
    } finally {
      setSaving(false)
    }
  }

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-2xl">
        <DialogHeader>
          <DialogTitle>{editing ? '编辑自动录制规则' : '新建自动录制规则'}</DialogTitle>
          <DialogDescription>
            按节目标题/副标题关键词匹配 EPG；同一 EPG 频道可绑定多个录制源，分别创建任务。
          </DialogDescription>
        </DialogHeader>

        <div className="space-y-4">
          <div className="grid gap-3 sm:grid-cols-2">
            <label className="space-y-1 text-sm">
              <span className="font-medium">规则名称</span>
              <Input value={name} onChange={(event) => setName(event.target.value)} placeholder="例如：晚间新闻" />
            </label>
            <label className="space-y-1 text-sm">
              <span className="font-medium">关键词（逗号分隔，命中任意一个）</span>
              <Input
                value={keywords}
                onChange={(event) => setKeywords(event.target.value)}
                placeholder="新闻, 足球, 纪录片"
              />
            </label>
            <label className="space-y-1 text-sm">
              <span className="font-medium">提前录制（分钟）</span>
              <Input
                type="number"
                min={0}
                max={1440}
                value={preOffset}
                onChange={(event) => setPreOffset(event.target.value)}
              />
            </label>
            <label className="space-y-1 text-sm">
              <span className="font-medium">延后录制（分钟）</span>
              <Input
                type="number"
                min={0}
                max={1440}
                value={postOffset}
                onChange={(event) => setPostOffset(event.target.value)}
              />
            </label>
          </div>

          <div className="flex items-center gap-2">
            <Switch checked={enabled} onCheckedChange={setEnabled} aria-label="启用自动录制规则" />
            <span className="text-sm">启用规则</span>
          </div>

          <div className="space-y-2">
            <div className="flex items-center justify-between gap-2">
              <span className="text-sm font-medium">EPG 频道与录制源</span>
              <Button type="button" variant="outline" size="sm" onClick={addBinding} disabled={bindings.length >= epgChannels.length}>
                <Plus className="mr-1 h-4 w-4" />
                添加频道绑定
              </Button>
            </div>
            {bindings.length === 0 && (
              <p className="rounded-md border border-dashed px-3 py-4 text-center text-xs text-muted-foreground">
                还没有绑定 EPG 频道。添加后为每个 EPG 频道选择一个或多个录制源。
              </p>
            )}
            {bindings.map((binding, index) => {
              const epgChannel = epgChannels.find((channel) => channel.id === binding.epgChannelId)
              const usedByOthers = new Set(
                bindings.filter((_, i) => i !== index).map((item) => item.epgChannelId),
              )
              const epgOptions = epgChannels.filter(
                (channel) => channel.id === binding.epgChannelId || !usedByOthers.has(channel.id),
              )
              return (
                <div key={`${binding.epgChannelId}-${index}`} className="space-y-2 rounded-md border p-3">
                  <div className="flex items-center gap-2">
                    <Popover
                      modal
                      open={epgPickerIndex === index}
                      onOpenChange={(next) => setEpgPickerIndex(next ? index : null)}
                    >
                      <PopoverTrigger asChild>
                        <Button
                          type="button"
                          variant="outline"
                          role="combobox"
                          className={cn(
                            'h-auto min-h-9 min-w-0 flex-1 justify-between py-1.5',
                            !epgChannel && 'text-muted-foreground',
                          )}
                        >
                          <span className="truncate">
                            {epgChannel?.name ?? (binding.epgChannelId ? `${binding.epgChannelId}（EPG 频道已缺失）` : '选择 EPG 频道')}
                          </span>
                          <ChevronsUpDown className="ml-2 h-4 w-4 shrink-0 opacity-50" />
                        </Button>
                      </PopoverTrigger>
                      <PopoverContent
                        className="flex max-h-[var(--radix-popover-content-available-height)] w-[var(--radix-popover-trigger-width)] flex-col overflow-hidden p-0"
                        align="start"
                        sideOffset={4}
                        collisionPadding={16}
                        onOpenAutoFocus={(event) => {
                          if (window.matchMedia('(pointer: coarse)').matches) {
                            event.preventDefault()
                          }
                        }}
                      >
                        <Command className="min-h-0 [&_[cmdk-input-wrapper]]:shrink-0">
                          <CommandInput placeholder="搜索 EPG 频道..." />
                          <CommandList className="min-h-0 overscroll-contain">
                            <CommandEmpty>未找到 EPG 频道</CommandEmpty>
                            <CommandGroup>
                              {epgOptions.map((channel) => (
                                <CommandItem
                                  key={channel.id}
                                  value={`${channel.id} ${channel.name}`}
                                  onSelect={() => {
                                    updateBinding(index, { epgChannelId: channel.id })
                                    setEpgPickerIndex(null)
                                  }}
                                >
                                  <Check
                                    className={cn(
                                      'mr-2 h-4 w-4 shrink-0',
                                      binding.epgChannelId === channel.id ? 'opacity-100' : 'opacity-0',
                                    )}
                                  />
                                  <span className="truncate">{channel.name}</span>
                                </CommandItem>
                              ))}
                            </CommandGroup>
                          </CommandList>
                        </Command>
                      </PopoverContent>
                    </Popover>
                    <Button
                      type="button"
                      variant="ghost"
                      size="icon"
                      className="h-8 w-8 shrink-0 text-destructive"
                      onClick={() => setBindings((current) => current.filter((_, i) => i !== index))}
                      aria-label="删除绑定"
                    >
                      <Trash2 className="h-4 w-4" />
                    </Button>
                  </div>
                  <div className="flex flex-wrap items-center gap-2">
                    <Popover
                      modal
                      open={sourcePickerIndex === index}
                      onOpenChange={(next) => setSourcePickerIndex(next ? index : null)}
                    >
                      <PopoverTrigger asChild>
                        <Button
                          type="button"
                          variant="outline"
                          size="sm"
                          role="combobox"
                          className="h-auto min-h-8 max-w-full justify-between gap-2 py-1"
                        >
                          <span className="truncate">
                            {binding.channelIds.length > 0
                              ? `录制源：${sourceNames(binding.channelIds, channels)}`
                              : '选择录制源'}
                          </span>
                          <ChevronsUpDown className="h-3.5 w-3.5 shrink-0 opacity-50" />
                        </Button>
                      </PopoverTrigger>
                      <PopoverContent
                        className="flex max-h-[var(--radix-popover-content-available-height)] w-72 flex-col overflow-hidden p-0 sm:w-80"
                        align="start"
                        sideOffset={4}
                        collisionPadding={16}
                        onOpenAutoFocus={(event) => {
                          if (window.matchMedia('(pointer: coarse)').matches) {
                            event.preventDefault()
                          }
                        }}
                      >
                        <Command className="min-h-0 [&_[cmdk-input-wrapper]]:shrink-0">
                          <CommandInput placeholder="搜索录制源..." />
                          <CommandList className="min-h-0 max-h-[min(55dvh,420px)] overscroll-contain">
                            <CommandEmpty>未找到录制频道</CommandEmpty>
                            {channelGroups.map(([group, groupChannels]) => (
                              <CommandGroup key={group} heading={group}>
                                {groupChannels.map((channel) => {
                                  const selected = binding.channelIds.includes(channel.id)
                                  const summary = formatChannelCodecSummaryLines(channelProfiles[channel.id])
                                  const codec = summary ? [summary.codec, summary.details].filter(Boolean).join(' · ') : ''
                                  return (
                                    <CommandItem
                                      key={channel.id}
                                      value={`${channel.id} ${channel.name} ${group} ${codec}`}
                                      className="gap-2 py-0.5"
                                      onSelect={() => toggleSource(index, channel.id)}
                                    >
                                      <Check
                                        className={cn(
                                          'mr-1 h-4 w-4 shrink-0',
                                          selected ? 'opacity-100' : 'opacity-0',
                                        )}
                                      />
                                      <ChannelLogo name={channel.name} className="h-6 w-10 shrink-0" />
                                      <div className="flex min-w-0 flex-1 flex-col">
                                        <div className="flex min-w-0 items-center gap-1.5">
                                          <span className="truncate text-sm leading-4">{channel.name}</span>
                                          <ChannelProtocolBadge url={channel.url} className="shrink-0" />
                                        </div>
                                        <span
                                          className="truncate text-[10px] leading-[14px] text-muted-foreground"
                                          title={summary?.codec}
                                        >
                                          {summary?.codec ?? '未检测编码'}
                                        </span>
                                        {summary?.details && (
                                          <span
                                            className="truncate text-[10px] leading-[14px] text-muted-foreground"
                                            title={summary.details}
                                          >
                                            {summary.details}
                                          </span>
                                        )}
                                      </div>
                                    </CommandItem>
                                  )
                                })}
                              </CommandGroup>
                            ))}
                          </CommandList>
                        </Command>
                      </PopoverContent>
                    </Popover>
                    {binding.channelIds.length > 0 && (
                      <span className="text-xs text-muted-foreground">已选 {binding.channelIds.length} 个源</span>
                    )}
                  </div>
                </div>
              )
            })}
          </div>

          {error && <p className="text-sm text-destructive">{error}</p>}
        </div>

        <DialogFooter className="gap-2 sm:gap-0">
          <Button type="button" variant="outline" onClick={() => onOpenChange(false)}>
            取消
          </Button>
          <Button type="button" onClick={() => void submit()} disabled={saving}>
            {saving ? '保存中…' : '保存'}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

const AutoRecPage = () => {
  const { channels, channelProfiles, autoRecRules, updateAutoRecRule, deleteAutoRecRule, syncAutoRecRules } = useAppContext()
  const [epgChannels, setEpgChannels] = useState<EpgChannel[]>([])
  const [formOpen, setFormOpen] = useState(false)
  const [editing, setEditing] = useState<AutoRecRule | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<AutoRecRule | null>(null)
  const [syncing, setSyncing] = useState(false)

  useEffect(() => {
    getEpgChannels()
      .then((data) => setEpgChannels(data ?? []))
      .catch(() => setEpgChannels([]))
  }, [])

  const channelName = useMemo(
    () => new Map(channels.map((channel) => [channel.id, channel.name])),
    [channels],
  )

  const openCreate = () => {
    setEditing(null)
    setFormOpen(true)
  }

  const openEdit = (rule: AutoRecRule) => {
    setEditing(rule)
    setFormOpen(true)
  }

  return (
    <div className="space-y-5">
      <PageHeader
        title="自动录制"
        description="按 EPG 节目关键词自动创建任务；节目表时间变化时自动跟随，手动调整过时间的任务会脱离跟随。"
        actions={(
          <>
            <Button
              variant="outline"
              className="flex-1 sm:flex-none"
              disabled={syncing}
              onClick={async () => {
                setSyncing(true)
                try {
                  await syncAutoRecRules()
                } finally {
                  setSyncing(false)
                }
              }}
            >
              <RefreshCw className={syncing ? 'h-4 w-4 animate-spin' : 'h-4 w-4'} />
              立即同步
            </Button>
            <Button onClick={openCreate} className="flex-1 sm:flex-none">
              <Plus className="h-4 w-4" />
              新建自动录制规则
            </Button>
          </>
        )}
      />

      {autoRecRules.length === 0 ? (
        <Card>
          <CardContent className="flex flex-col items-center justify-center gap-3 py-14 text-center">
            <span className="grid h-12 w-12 place-items-center rounded-xl border border-border bg-muted/40 text-muted-foreground">
              <Sparkles className="h-5 w-5" />
            </span>
            <div>
              <p className="text-sm font-medium text-foreground">暂无自动录制规则</p>
              <p className="mt-1 text-xs text-muted-foreground">点击右上角「新建自动录制规则」，按 EPG 关键词自动排程。</p>
            </div>
          </CardContent>
        </Card>
      ) : (
        <div className="grid gap-3 lg:grid-cols-2">
          {autoRecRules.map((rule) => (
            <Card key={rule.id} className={rule.enabled ? undefined : 'opacity-60'}>
              <CardContent className="space-y-3 p-4">
                <div className="flex items-start justify-between gap-3">
                  <div className="min-w-0">
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="truncate font-medium">{rule.name}</span>
                      <Badge variant={rule.enabled ? 'default' : 'secondary'}>{rule.enabled ? '启用' : '停用'}</Badge>
                    </div>
                    <div className="mt-1 flex flex-wrap gap-1">
                      {rule.keywords.map((keyword) => (
                        <Badge key={keyword} variant="outline" className="text-[10px]">
                          {keyword}
                        </Badge>
                      ))}
                    </div>
                  </div>
                  <Switch
                    checked={rule.enabled}
                    onCheckedChange={(checked) => void updateAutoRecRule(rule.id, toPayload(rule, checked))}
                    aria-label={`启用 ${rule.name}`}
                  />
                </div>

                <div className="space-y-1 text-xs text-muted-foreground">
                  {rule.bindings.map((binding) => (
                    <div key={binding.epgChannelId} className="flex flex-wrap gap-x-1">
                      <span className="font-medium text-foreground">{binding.epgChannelName || binding.epgChannelId}</span>
                      <span>→</span>
                      <span>
                        {binding.channelIds
                          .map((id) => channelName.get(id) ?? `#${id}`)
                          .join('、')}
                      </span>
                    </div>
                  ))}
                </div>

                <div className="flex flex-wrap items-center justify-between gap-2 text-xs text-muted-foreground">
                  <span>
                    提前 {rule.preOffsetMinutes} / 延后 {rule.postOffsetMinutes} 分钟
                    {rule.lastSyncAt ? ` · 上次同步 ${formatDateTime(new Date(rule.lastSyncAt))}` : ''}
                  </span>
                  <div className="flex gap-1">
                    <Button variant="ghost" size="icon" className="h-8 w-8" onClick={() => openEdit(rule)} title="编辑规则">
                      <Pencil className="h-4 w-4" />
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon"
                      className="h-8 w-8 text-destructive hover:text-destructive"
                      onClick={() => setDeleteTarget(rule)}
                      title="删除规则"
                    >
                      <Trash2 className="h-4 w-4" />
                    </Button>
                  </div>
                </div>
              </CardContent>
            </Card>
          ))}
        </div>
      )}

      <RuleDialog
        open={formOpen}
        onOpenChange={setFormOpen}
        editing={editing}
        epgChannels={epgChannels}
        channels={channels}
        channelProfiles={channelProfiles}
      />

      <AlertDialog open={deleteTarget != null} onOpenChange={(open) => !open && setDeleteTarget(null)}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>删除自动录制规则？</AlertDialogTitle>
            <AlertDialogDescription>
              尚未开始且未手动调整的自动任务会被清理；已手动调整或已开始的任务保留。
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>取消</AlertDialogCancel>
            <AlertDialogAction
              className="bg-destructive hover:bg-destructive/90"
              onClick={() => {
                if (deleteTarget) void deleteAutoRecRule(deleteTarget.id)
                setDeleteTarget(null)
              }}
            >
              删除
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  )
}

export default AutoRecPage
