import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import * as z from 'zod'
import { useVirtualizer } from '@tanstack/react-virtual'
import { Activity, AlertCircle, CheckCircle2, CircleDot, FileDown, FileUp, FlaskConical, Info, Loader2, MoreHorizontal, Plus, Save, Settings2, Square, Tags, Trash2 } from 'lucide-react'
import { toast } from 'sonner'

import { useAppContext } from '../../app/context'
import { bulkEditChannels, createTasks, deleteChannels, startChannelScan, stopChannelScan } from '../../services/api'
import type { ChannelBulkEditItem, ChannelConfig, ChannelProbeResult, CreateTaskPayload } from '../../types'
import { formatDateTime } from '../shared/format'
import ChannelLogo from '../shared/ChannelLogo'
import PageHeader from '../shared/PageHeader'
import {
  formatProbeAudioBitrate,
  formatProbeBitrate,
  formatProbeBitrateSummary,
  formatProbeVideoBitrate,
} from '../shared/channel-probe'
import PlayLinkMenu from '../shared/play-link-menu'
import { downloadM3u, playbackUrls } from '../shared/m3u-download'
import { getRecordingSourceMode } from '../shared/recording-source'
import TaskFormDialog from '../tasks/TaskFormDialog'
import { ChannelProtocolBadge, getChannelProtocol } from '@/components/channel-protocol-badge'
import { cn } from '@/lib/utils'
import ChannelRecordingSimulationDialog from './ChannelRecordingSimulationDialog'
import { useChannelDiagnostics } from './useChannelDiagnostics'

import { Button } from "@/components/ui/button"
import { Badge } from "@/components/ui/badge"
import {
  Card,
  CardContent,
  CardHeader,
} from "@/components/ui/card"
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
import {
  Form,
  FormControl,
  FormField,
  FormItem,
  FormLabel,
  FormMessage,
} from "@/components/ui/form"
import { Input } from "@/components/ui/input"
import { ResizableTable, ResizableTableCell, ResizableTableHead, TableLayoutMenu } from '@/components/ui/resizable-table'
import { useTableLayout } from '@/components/ui/use-table-layout'
import type { TableColumnWidth } from '@/components/ui/table-column-widths'
import {
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/components/ui/table"
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from "@/components/ui/alert-dialog"
import {
  Tooltip,
  TooltipContent,
  TooltipProvider,
  TooltipTrigger,
} from "@/components/ui/tooltip"
import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuSub,
  DropdownMenuSubContent,
  DropdownMenuSubTrigger,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'

const PROBE_CONCURRENCY_KEY = 'rtsp_probe_concurrency'
const PROBE_RETRIES_KEY = 'rtsp_probe_retries'
const ALL_GROUPS = '__all_groups__'
const ALL_FILTER_VALUE = '__all_filter__'
const UNGROUPED = '__ungrouped__'
const NEW_GROUP_VALUE = '__new_group__'

const CHANNEL_TABLE_COLUMNS: readonly TableColumnWidth[] = [
  { id: 'select', width: 40 },
  { id: 'id', label: 'ID', width: 64 },
  { id: 'name', label: '名称', width: 230, grow: true, resize: { min: 144, max: 520 } },
  { id: 'group', label: '分组', hideable: true, collapsePriority: 2, width: 130, resize: { min: 112, max: 320 } },
  { id: 'protocol', label: '协议', hideable: true, collapsePriority: 1, width: 72 },
  { id: 'url', label: '地址', hideable: true, width: 260, grow: true, resize: { min: 180, max: 800 } },
  { id: 'probe', label: '检测', hideable: true, collapsePriority: 3, width: 230, resize: { min: 168, max: 520 } },
  { id: 'actions', width: 256 },
]

const clampProbeSetting = (value: number, min: number, max: number) =>
  Math.min(max, Math.max(min, Math.round(value)))

const readProbeSetting = (key: string, fallback: number, min: number, max: number) => {
  try {
    const raw = localStorage.getItem(key)
    const parsed = raw === null ? Number.NaN : Number(raw)
    return Number.isFinite(parsed) ? clampProbeSetting(parsed, min, max) : fallback
  } catch {
    return fallback
  }
}

const channelSchema = z.object({
  name: z.string().min(1, "请输入频道名称"),
  url: z.string().min(1, "请输入频道地址"),
  group: z.string().optional(),
})

type ChannelFormValues = z.infer<typeof channelSchema>

type ChannelDraft = { name: string; url: string; group: string }

const hasChannelChanges = (channel: ChannelConfig, draft?: ChannelDraft) => !!draft && (
  draft.name !== channel.name || draft.url !== channel.url || draft.group !== (channel.group ?? '')
)

const canPlayChannel = (channel: ChannelConfig) => /^(rtsp|rtp|udp|https?):\/\//i.test(channel.url.trim())
const channelPlayPath = (id: number) => `/api/channels/${id}/play.ts`

type M3uExportMode = 'proxy' | 'original'

const exportChannelPlaylist = async (
  channels: readonly ChannelConfig[],
  fileName: string,
  useAuth: boolean,
  mode: M3uExportMode,
) => {
  if (mode === 'original') {
    const entries = new Map<number, { name: string; group?: string | null; url: string }>()
    for (const channel of channels) {
      const url = channel.url.trim()
      if (!url || entries.has(channel.id)) continue
      entries.set(channel.id, { name: channel.name, group: channel.group, url })
    }

    if (entries.size === 0) {
      toast.error('没有可导出的频道')
      return
    }

    downloadM3u(fileName, [...entries.values()])
    const omitted = channels.length - entries.size
    toast.success(`已导出 ${entries.size} 个频道（原始地址）${omitted > 0 ? `，跳过 ${omitted} 个不可导出的条目` : ''}`)
    return
  }

  const entries = new Map<number, { name: string; group?: string | null; url: string }>()
  for (const channel of channels) {
    if (!canPlayChannel(channel) || entries.has(channel.id)) continue
    entries.set(channel.id, { name: channel.name, group: channel.group, url: channelPlayPath(channel.id) })
  }

  if (entries.size === 0) {
    toast.error('没有支持转发播放的频道可导出')
    return
  }

  const playlist = [...entries.values()]
  const urls = await playbackUrls(playlist.map(entry => entry.url), useAuth)
  if (urls.length !== playlist.length) return
  downloadM3u(fileName, playlist.map((entry, index) => ({ ...entry, url: urls[index] })))
  const omitted = channels.length - entries.size
  toast.success(`已导出 ${entries.size} 个频道（代理地址）${omitted > 0 ? `，跳过 ${omitted} 个不可导出的条目` : ''}`)
}

const trackLabels = (tracks: ChannelProbeResult['videoTracks']) => {
  const labels = tracks.map((track) => track.label).filter(Boolean)
  return labels.length > 0 ? labels.join(' / ') : '未识别'
}

const probeLabels = { all: '全部', accessible: '可访问', offline: '异常', idle: '未检测', checking: '检测中' }
type ProbeFilter = keyof typeof probeLabels

const probeStatus = (probe: ChannelProbeResult | undefined, checking: boolean) => {
  if (checking) return 'checking'
  if (!probe) return 'idle'
  return probe.accessible ? 'accessible' : 'offline'
}

const probeErrorHint = (url: string) => {
  const value = url.trim().toLowerCase()
  if (value.startsWith('rtp://') || value.startsWith('udp://') ||
      value.includes('/rtp/') || value.includes('/udp/')) {
    return '检查组播地址、VLAN、防火墙和多网卡 localaddr 配置。'
  }
  if (value.startsWith('rtsp://')) {
    return '检查 RTSP 地址、鉴权信息和服务器状态。'
  }
  return '检查频道地址、上游服务和网络连通性。'
}

const ChannelsPage = () => {
  const layout = useTableLayout('channels', CHANNEL_TABLE_COLUMNS)
  const { appConfig, channels, addChannel, updateChannel, deleteChannel, reloadChannels, reloadChannelProfiles, reloadTasks } = useAppContext()
  const [drafts, setDrafts] = useState<Record<number, ChannelDraft>>({})
  const [detailChannelId, setDetailChannelId] = useState<number | null>(null)
  const [simulationChannelId, setSimulationChannelId] = useState<number | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<ChannelConfig | null>(null)
  const [batchChannels, setBatchChannels] = useState<ChannelConfig[]>([])
  const [batchErrors, setBatchErrors] = useState<Map<number, string>>(new Map())
  const [recordingChannelId, setRecordingChannelId] = useState<number | null>(null)
  const simulationChannel = channels.find((channel) => channel.id === simulationChannelId)
  const [selectedChannelIds, setSelectedChannelIds] = useState<Set<number>>(() => new Set())
  const [groupFilter, setGroupFilter] = useState(ALL_GROUPS)
  const [channelSearch, setChannelSearch] = useState('')
  const [probeFilter, setProbeFilter] = useState<ProbeFilter>('all')
  const [protocol, setProtocol] = useState('')
  const [resolution, setResolution] = useState('')
  const [codec, setCodec] = useState('')
  const [bulkDeleteOpen, setBulkDeleteOpen] = useState(false)
  const [probeConcurrency, setProbeConcurrency] = useState(() => readProbeSetting(PROBE_CONCURRENCY_KEY, 3, 1, 10))
  const [probeRetries, setProbeRetries] = useState(() => readProbeSetting(PROBE_RETRIES_KEY, 0, 0, 5))
  const [probeSettingsOpen, setProbeSettingsOpen] = useState(false)
  const [removeInvalidOpen, setRemoveInvalidOpen] = useState(false)
  const [addOpen, setAddOpen] = useState(false)
  const [newGroupChannelId, setNewGroupChannelId] = useState<number | null>(null)
  const [newGroupForAdd, setNewGroupForAdd] = useState(false)
  const [newGroupName, setNewGroupName] = useState('')
  const [bulkGroupOpen, setBulkGroupOpen] = useState(false)
  const [bulkGroupValue, setBulkGroupValue] = useState(UNGROUPED)
  const [bulkGroupNewName, setBulkGroupNewName] = useState('')
  const [groupManagerOpen, setGroupManagerOpen] = useState(false)
  const [renameDrafts, setRenameDrafts] = useState<Record<string, string>>({})
  const [groupDeleteTarget, setGroupDeleteTarget] = useState<string | null>(null)
  const [groupSubmitting, setGroupSubmitting] = useState(false)
  const [scanPending, setScanPending] = useState(false)
  const { snapshot, synced, refresh } = useChannelDiagnostics()
  const probeProgress = snapshot?.scan
  const scanning = probeProgress != null
  const scanUnavailable = !synced || scanPending
  const probes = useMemo(
    () => Object.fromEntries((snapshot?.probes ?? []).map((result) => [result.channelId, result])),
    [snapshot?.probes],
  )
  const probingIds = useMemo(() => new Set(probeProgress?.activeChannelIds), [probeProgress?.activeChannelIds])
  const simulations = useMemo(
    () => Object.fromEntries((snapshot?.simulations ?? []).map((run) => [run.channelId, run])),
    [snapshot?.simulations],
  )
  const scanId = probeProgress?.id

  const form = useForm<ChannelFormValues>({
    resolver: zodResolver(channelSchema),
    defaultValues: {
      name: '',
      url: '',
      group: '',
    },
  })
  const urlValue = form.watch('url')
  const groupValue = form.watch('group')

  useEffect(() => {
    if (scanId === undefined) void reloadChannelProfiles()
  }, [scanId, reloadChannelProfiles])

  useEffect(() => {
    try {
      localStorage.setItem(PROBE_CONCURRENCY_KEY, String(probeConcurrency))
    } catch {
      // localStorage 不可用时仅本次会话生效
    }
  }, [probeConcurrency])

  useEffect(() => {
    try {
      localStorage.setItem(PROBE_RETRIES_KEY, String(probeRetries))
    } catch {
      // localStorage 不可用时仅本次会话生效
    }
  }, [probeRetries])

  const groupOptions = useMemo(() => {
    const groups = new Set<string>()
    for (const channel of channels) {
      const group = channel.group?.trim()
      if (group) {
        groups.add(group)
      }
    }
    return [...groups].sort((left, right) => left.localeCompare(right, 'zh-CN'))
  }, [channels])

  const groupStats = useMemo(() => {
    const counts = new Map<string, number>()
    for (const channel of channels) {
      const group = channel.group?.trim()
      if (group) {
        counts.set(group, (counts.get(group) ?? 0) + 1)
      }
    }
    return [...counts.entries()].sort(([left], [right]) => left.localeCompare(right, 'zh-CN'))
  }, [channels])

  const addGroupOptions = groupValue && !groupOptions.includes(groupValue)
    ? [...groupOptions, groupValue].sort((left, right) => left.localeCompare(right, 'zh-CN'))
    : groupOptions

  useEffect(() => {
    if (!groupManagerOpen) {
      return
    }
    setRenameDrafts((previous) => {
      const next: Record<string, string> = {}
      let changed = false
      for (const [group] of groupStats) {
        next[group] = previous[group] ?? group
        if (next[group] !== previous[group]) {
          changed = true
        }
      }
      if (Object.keys(next).length !== Object.keys(previous).length) {
        changed = true
      }
      return changed ? next : previous
    })
  }, [groupManagerOpen, groupStats])

  const filterOptions = useMemo(() => {
    const protocols = new Set<string>()
    const resolutions = new Set<string>()
    const codecs = new Set<string>()
    for (const channel of channels) {
      protocols.add(getChannelProtocol(channel.url).label)
      const result = probes[channel.id]
      if (!result?.accessible) continue
      if (result.resolution) resolutions.add(result.resolution)
      for (const track of result.videoTracks) {
        if (track.label) codecs.add(track.label)
      }
    }
    return { protocols: [...protocols].sort(), resolutions: [...resolutions].sort(), codecs: [...codecs].sort() }
  }, [channels, probes])

  const { filteredChannels, probeSummary } = useMemo(() => {
    const query = channelSearch.trim().toLowerCase()
    const counts = { all: 0, accessible: 0, offline: 0, idle: 0, checking: 0 }
    const filtered = channels.filter((channel) => {
      const group = channel.group?.trim() || UNGROUPED
      if (groupFilter !== ALL_GROUPS && groupFilter !== group) return false
      if (query && !channel.name.toLowerCase().includes(query) && !channel.url.toLowerCase().includes(query)) return false
      if (protocol && getChannelProtocol(channel.url).label !== protocol) return false
      const probe = probes[channel.id]
      if (resolution && (!probe?.accessible || probe.resolution !== resolution)) return false
      if (codec && (!probe?.accessible || !probe.videoTracks.some(track => track.label === codec))) return false
      const status = probeStatus(probe, probingIds.has(channel.id))
      counts.all++
      counts[status]++
      return probeFilter === 'all' || probeFilter === status
    })
    return { filteredChannels: filtered, probeSummary: counts }
  }, [channels, probes, probingIds, groupFilter, channelSearch, protocol, resolution, codec, probeFilter])

  const extraFilterCount = [protocol, resolution, codec].filter(Boolean).length
  const hasFilters = groupFilter !== ALL_GROUPS || Boolean(channelSearch.trim()) || probeFilter !== 'all' || extraFilterCount > 0
  const resetFilters = () => {
    setChannelSearch('')
    setGroupFilter(ALL_GROUPS)
    setProtocol('')
    setResolution('')
    setCodec('')
    setProbeFilter('all')
  }

  const tableRef = useRef<HTMLTableElement>(null)
  const tableVirtualizer = useVirtualizer({
    count: filteredChannels.length,
    getScrollElement: () => tableRef.current?.parentElement ?? null,
    estimateSize: () => layout.compact ? 44 : 56,
    overscan: 5,
    getItemKey: (index) => filteredChannels[index]?.id ?? index,
  })
  useLayoutEffect(() => {
    // 列宽、可见列和密度都会影响检测信息的换行及行高。
    tableVirtualizer.measure()
    tableRef.current?.querySelectorAll('tbody tr[data-index]').forEach(row => tableVirtualizer.measureElement(row))
  }, [tableVirtualizer, layout.visibleColumns, layout.compact, layout.overrides])
  const tableItems = tableVirtualizer.getVirtualItems()
  const tablePaddingTop = tableItems[0]?.start ?? 0
  const tablePaddingBottom = tableItems.length > 0
    ? tableVirtualizer.getTotalSize() - tableItems[tableItems.length - 1].end
    : 0

  // 移动端卡片列表虚拟化：只渲染可视区附近的卡片
  const cardScrollRef = useRef<HTMLDivElement>(null)
  const cardVirtualizer = useVirtualizer({
    count: filteredChannels.length,
    getScrollElement: () => cardScrollRef.current,
    estimateSize: () => 300,
    overscan: 4,
    getItemKey: (index) => filteredChannels[index]?.id ?? index,
  })

  useEffect(() => {
    tableRef.current?.parentElement?.scrollTo({ top: 0 })
    cardScrollRef.current?.scrollTo({ top: 0 })
    setSelectedChannelIds(new Set())
  }, [groupFilter, channelSearch, protocol, resolution, codec, probeFilter])

  useEffect(() => {
    if (groupFilter === ALL_GROUPS || groupFilter === UNGROUPED) {
      return
    }
    if (!groupOptions.includes(groupFilter)) {
      setGroupFilter(ALL_GROUPS)
      setSelectedChannelIds(new Set())
    }
  }, [groupFilter, groupOptions])

  const { invalidChannels, uncheckedChannels } = useMemo(() => {
    const invalidChannels: ChannelConfig[] = []
    const uncheckedChannels: ChannelConfig[] = []
    for (const channel of filteredChannels) {
      if (hasChannelChanges(channel, drafts[channel.id]) || probingIds.has(channel.id)) continue
      const probe = probes[channel.id]
      if (!probe) uncheckedChannels.push(channel)
      else if (!probe.accessible) invalidChannels.push(channel)
    }
    return { invalidChannels, uncheckedChannels }
  }, [filteredChannels, drafts, probes, probingIds])

  const selectedChannels = useMemo(
    () => filteredChannels.filter((channel) => selectedChannelIds.has(channel.id)),
    [filteredChannels, selectedChannelIds],
  )
  const selectedCount = selectedChannels.length
  const allSelected = filteredChannels.length > 0 && filteredChannels.every((channel) => selectedChannelIds.has(channel.id))
  const someSelected = !allSelected && filteredChannels.some((channel) => selectedChannelIds.has(channel.id))

  const openBatchRecording = () => {
    const changed = selectedChannels.find(channel => hasChannelChanges(channel, drafts[channel.id]))
    if (changed) {
      toast.error(`请先保存「${changed.name}」的频道修改`)
      return
    }
    const unsupported = selectedChannels.find(channel => !getRecordingSourceMode(channel.url))
    if (unsupported) {
      toast.error(`「${unsupported.name}」的地址不支持录制，请取消勾选或修改地址`)
      return
    }
    setBatchErrors(new Map())
    setBatchChannels(selectedChannels)
  }

  const submitBatchRecording = async (payloads: CreateTaskPayload[]) => {
    try {
      const result = await createTasks(payloads)
      const errors = new Map(result.failedItems.map(item => [item.id, item.message]))
      setBatchErrors(errors)
      setBatchChannels(batchChannels.filter(channel => errors.has(channel.id)))
      setSelectedChannelIds(new Set(errors.keys()))
      if (result.failed) {
        toast.warning(`已创建 ${result.succeeded} 个任务，${result.failed} 个频道未创建`)
        void reloadChannels()
      } else {
        toast.success(`已创建 ${result.succeeded} 个录制任务`)
      }
    } catch {
      // 请求错误由 API 层提示，保留本次选择和时段。
    } finally {
      void reloadTasks()
    }
  }

  const toggleChannelSelection = (id: number) => {
    setSelectedChannelIds((previous) => {
      const next = new Set(previous)
      if (next.has(id)) {
        next.delete(id)
      } else {
        next.add(id)
      }
      return next
    })
  }

  const toggleAllChannels = () => {
    setSelectedChannelIds((previous) => {
      const next = new Set(previous)
      if (allSelected) {
        filteredChannels.forEach((channel) => next.delete(channel.id))
      } else {
        filteredChannels.forEach((channel) => next.add(channel.id))
      }
      return next
    })
  }

  useEffect(() => {
    const visibleIds = new Set(filteredChannels.map((channel) => channel.id))
    setSelectedChannelIds((previous) => {
      let changed = false
      const next = new Set<number>()
      for (const id of previous) {
        if (visibleIds.has(id)) {
          next.add(id)
        } else {
          changed = true
        }
      }
      return changed ? next : previous
    })
  }, [filteredChannels])

  const runProbe = async (ids: number[]) => {
    if (ids.length === 0 || scanning || scanUnavailable) return

    setScanPending(true)
    try {
      await startChannelScan(ids, probeConcurrency, probeRetries)
    } catch {
      // 错误由 API 提示处理。
    } finally {
      await refresh()
      setScanPending(false)
    }
  }

  const stopProbe = async () => {
    if (!probeProgress || probeProgress.stopping || scanUnavailable) return

    setScanPending(true)
    try {
      await stopChannelScan(probeProgress.id)
    } catch {
      // 检测可能已在请求到达前结束，以后端快照为准。
    } finally {
      await refresh()
      setScanPending(false)
    }
  }

  const savedChannels = (targets: ChannelConfig[]) => {
    const saved = targets.filter(channel => !probingIds.has(channel.id) && !hasChannelChanges(channel, drafts[channel.id]))
    if (saved.length < targets.length) toast.info(`已跳过 ${targets.length - saved.length} 个检测中或尚未保存的频道`)
    return saved
  }

  const probeChannels = (targets: ChannelConfig[]) => void runProbe(savedChannels(targets).map(channel => channel.id))
  const exportChannels = (targets: readonly ChannelConfig[], fileName: string, mode: M3uExportMode) =>
    void exportChannelPlaylist(targets, fileName, appConfig?.useAuth !== false, mode)

  const exportFiltered = (mode: M3uExportMode) => {
    const saved = savedChannels(filteredChannels)
    if (saved.length) exportChannels(saved, '筛选频道', mode)
  }

  const assignGroupToChannels = useCallback(async (ids: number[], group: string | null, oldGroup?: string) => {
    if (ids.length === 0) {
      return null
    }

    setGroupSubmitting(true)
    try {
      const items: ChannelBulkEditItem[] = ids.map((id) => group === null
        ? { id, clearGroup: true }
        : { id, group })
      const result = await bulkEditChannels(items)
      setDrafts((previous) => {
        const next = { ...previous }
        for (const id of result.succeededIds) {
          const draft = previous[id]
          // 重命名或删除分组时，保留行内已改选的其他分组。
          if (!draft || (oldGroup !== undefined && draft.group !== oldGroup)) continue
          next[id] = { ...draft, group: group ?? '' }
        }
        return next
      })
      if (result.failed === 0) {
        toast.success(`已更新 ${result.succeeded} 个频道的分组`)
      } else if (result.succeeded > 0) {
        toast.info(`已更新 ${result.succeeded} 个频道，${result.failed} 个失败`)
      } else {
        toast.error('分组更新失败')
      }
      await reloadChannels()
      return result
    } catch {
      toast.error('分组更新失败')
      return null
    } finally {
      setGroupSubmitting(false)
    }
  }, [reloadChannels])

  const openGroupManager = () => {
    setRenameDrafts(Object.fromEntries(groupStats.map(([group]) => [group, group])))
    setGroupManagerOpen(true)
  }

  const onRenameGroup = async (oldGroup: string) => {
    const newName = (renameDrafts[oldGroup] ?? oldGroup).trim()
    if (!newName) {
      toast.error('分组名称不能为空')
      return
    }
    if (newName === oldGroup) {
      return
    }
    const ids = channels
      .filter((channel) => (channel.group?.trim() || '') === oldGroup)
      .map((channel) => channel.id)
    if (ids.length === 0) {
      return
    }
    await assignGroupToChannels(ids, newName, oldGroup)
  }

  const onDeleteGroup = async () => {
    const target = groupDeleteTarget
    if (!target) {
      return
    }
    const ids = channels
      .filter((channel) => (channel.group?.trim() || '') === target)
      .map((channel) => channel.id)
    setGroupDeleteTarget(null)
    await assignGroupToChannels(ids, null, target)
  }

  const onBulkGroupApply = async () => {
    const target = bulkGroupNewName.trim() || (bulkGroupValue === UNGROUPED ? null : bulkGroupValue)
    const result = await assignGroupToChannels(selectedChannels.map((channel) => channel.id), target)
    if (!result) {
      return
    }
    setBulkGroupOpen(false)
    if (result.failed === 0) {
      setSelectedChannelIds(new Set())
    } else {
      setSelectedChannelIds(new Set(result.failedItems.map((failure) => failure.id)))
    }
  }

  const closeNewGroupDialog = () => {
    setNewGroupChannelId(null)
    setNewGroupForAdd(false)
    setNewGroupName('')
  }

  const confirmNewGroup = () => {
    const name = newGroupName.trim()
    if (!name) {
      toast.error('分组名称不能为空')
      return
    }
    if (newGroupForAdd) {
      form.setValue('group', name, { shouldDirty: true, shouldValidate: true })
      closeNewGroupDialog()
      return
    }
    if (newGroupChannelId === null) {
      return
    }
    const channel = channels.find((item) => item.id === newGroupChannelId)
    if (!channel) {
      closeNewGroupDialog()
      return
    }
    const base = drafts[newGroupChannelId] ?? {
      name: channel.name,
      url: channel.url,
      group: channel.group ?? '',
    }
    setDrafts((previous) => ({
      ...previous,
      [newGroupChannelId]: { ...base, group: name },
    }))
    closeNewGroupDialog()
  }

  const removeChannels = useCallback(async (ids: number[]) => {
    if (ids.length === 0) {
      return
    }

    try {
      const result = await deleteChannels(ids)
      if (result.failed === 0) {
        toast.success(`已删除 ${result.succeeded} 个频道`)
      } else if (result.succeeded > 0) {
        toast.info(`已删除 ${result.succeeded} 个频道，${result.failed} 个失败`)
      } else {
        toast.error('批量删除失败')
      }

      const succeededSet = new Set(result.succeededIds)
      setSelectedChannelIds((previous) => new Set([...previous].filter((id) => !succeededSet.has(id))))
      await reloadChannels()
      void reloadChannelProfiles()
      void refresh()
    } catch {
      toast.error('批量删除失败')
    }
  }, [reloadChannels, reloadChannelProfiles, refresh])

  const onBulkDelete = async () => {
    const ids = selectedChannels.map((channel) => channel.id)
    setBulkDeleteOpen(false)
    await removeChannels(ids)
  }

  const onRemoveInvalid = async () => {
    const ids = invalidChannels.map((channel) => channel.id)
    setRemoveInvalidOpen(false)
    await removeChannels(ids)
  }

  const selectedProbeChannel = channels.find((channel) => channel.id === detailChannelId)
  const selectedProbe = detailChannelId === null ? undefined : probes[detailChannelId]
  const selectedProbeChecking = detailChannelId !== null && probingIds.has(detailChannelId)

  const onAdd = async (values: ChannelFormValues) => {
    const added = await addChannel({
      name: values.name.trim(),
      url: values.url.trim(),
      group: values.group?.trim() || null,
    })
    if (added) {
      form.reset()
      setAddOpen(false)
    }
  }

  const onSave = useCallback(
    async (id: number) => {
      const draft = drafts[id]
      if (!draft || !draft.name.trim() || !draft.url.trim()) {
        toast.error('频道名称与地址不能为空')
        return
      }
      const original = channels.find((channel) => channel.id === id)
      const nextGroup = draft.group.trim() || null
      const saved = await updateChannel({ id, name: draft.name.trim(), url: draft.url.trim(), group: nextGroup })
      if (!saved) return

      setDrafts((prev) => {
        if (prev[id] !== draft) return prev
        const next = { ...prev }
        delete next[id]
        return next
      })
      if (original && original.url !== draft.url) void refresh()
      if (groupFilter !== ALL_GROUPS) {
        const stillVisible = groupFilter === UNGROUPED ? !nextGroup : nextGroup === groupFilter
        if (!stillVisible) {
          setSelectedChannelIds((prev) => {
            const next = new Set(prev)
            next.delete(id)
            return next
          })
        }
      }
    },
    [channels, drafts, groupFilter, refresh, updateChannel],
  )

  const renderProbeStatus = (probe: ChannelProbeResult | undefined, checking: boolean, layout: 'card' | 'table' = 'card') => {
    const verdictBadge = probe ? (
      <Badge
        variant="outline"
        className={cn('shrink-0 px-1.5 py-0 text-[10px]',
          probe.accessible
            ? 'border-success/30 bg-success/10 text-success'
            : 'border-destructive/30 bg-destructive/10 text-destructive')}
      >
        {probe.accessible ? <CheckCircle2 className="mr-1 h-3 w-3" /> : <AlertCircle className="mr-1 h-3 w-3" />}
        {probe.accessible ? '可访问' : '不可访问'}
      </Badge>
    ) : null

    if (checking) {
      if (layout === 'table') {
        return (
          <span className="inline-flex items-center gap-1.5 whitespace-nowrap text-xs text-muted-foreground">
            <Loader2 className="h-3.5 w-3.5 animate-spin text-primary" />
            检测中…
          </span>
        )
      }
      return (
        <div className="flex items-center gap-2 text-xs text-muted-foreground">
          <Loader2 className="h-3.5 w-3.5 animate-spin text-primary" />
          <div>
            <div className="font-medium text-foreground">检测中…</div>
            <div>每次采样约 5 秒</div>
          </div>
        </div>
      )
    }

    if (probe) {
      if (layout === 'table') {
        const summary = probe.accessible
          ? [trackLabels(probe.videoTracks), trackLabels(probe.audioTracks)].filter(Boolean).join(' + ')
          : (probe.errorMessage ?? '未收到有效数据')
        const fullDetail = probe.accessible
          ? [probe.resolution, formatProbeBitrateSummary(probe) ?? '码率未识别'].filter(Boolean).join(' · ')
          : ''
        const compactBitrate = probe.videoBitrateKbps
          ? formatProbeVideoBitrate(probe.videoBitrateKbps)
          : probe.audioBitrateKbps
            ? formatProbeAudioBitrate(probe.audioBitrateKbps)
            : formatProbeBitrate(probe.bitrateKbps)
        const detail = probe.accessible
          ? [probe.resolution, compactBitrate].filter(Boolean).join(' · ')
          : ''
        const title = probe.accessible
          ? `${fullDetail} · ${formatDateTime(new Date(probe.checkedAt))} · ${probe.elapsedSeconds.toFixed(1)}s`
          : `${summary} · ${formatDateTime(new Date(probe.checkedAt))} · ${probe.elapsedSeconds.toFixed(1)}s`
        return (
          <div className="flex min-w-0 flex-col gap-0.5" title={title}>
            <div className="flex min-w-0 items-center gap-1.5">
              {verdictBadge}
              <span className={cn('truncate text-[11px]', probe.accessible ? 'text-muted-foreground' : 'text-destructive')}>
                {summary || '未识别轨道'}
              </span>
            </div>
            {probe.accessible && detail && (
              <span className="truncate text-[11px] tabular-nums text-muted-foreground">{detail}</span>
            )}
          </div>
        )
      }
      const trackLabelClassName = 'max-w-[110px] truncate font-mono text-[10px] text-muted-foreground'
      return (
        <div className="space-y-1">
          <div className="flex flex-wrap items-center gap-1.5">
            {verdictBadge}
            {probe.accessible && probe.videoTracks.length > 0 && (
              <span className={trackLabelClassName} title={trackLabels(probe.videoTracks)}>
                {trackLabels(probe.videoTracks)}
              </span>
            )}
            {probe.accessible && probe.audioTracks.length > 0 && (
              <span className={trackLabelClassName} title={trackLabels(probe.audioTracks)}>
                + {trackLabels(probe.audioTracks)}
              </span>
            )}
          </div>
          {probe.accessible ? (
            <div className="text-[11px] text-muted-foreground">
              {probe.resolution && `${probe.resolution} · `}{formatProbeBitrateSummary(probe) ?? '码率未识别'}
            </div>
          ) : (
            <div className="break-words text-[11px] text-destructive">
              {probe.errorMessage ?? '未收到有效数据'}
            </div>
          )}
          <div className="text-[10px] text-muted-foreground">
            {formatDateTime(new Date(probe.checkedAt))} · {probe.elapsedSeconds.toFixed(1)}s
            {probe.attempts && probe.attempts > 1 ? ` · 尝试 ${probe.attempts} 次` : ''}
          </div>
        </div>
      )
    }
    return <span className="text-xs text-muted-foreground">{snapshot ? '未检测' : '—'}</span>
  }

  const renderChannelActions = (
    channel: ChannelConfig,
    options: { hasChanged: boolean; checking: boolean; simulationActive: boolean; simulationStopping: boolean; wrap?: boolean; showUnsaved?: boolean },
  ) => {
    const { hasChanged, checking, simulationActive, simulationStopping, wrap, showUnsaved = true } = options
    const recordingSourceAvailable = Boolean(getRecordingSourceMode(channel.url))
    return (
      <div className={cn('flex items-center gap-1 lg:gap-0.5', wrap && 'flex-wrap')}>
        {hasChanged && showUnsaved && <span className="shrink-0 text-[11px] font-medium text-warning">未保存</span>}
        {simulationActive && (
          <Button variant="ghost" size="sm" className="h-8 shrink-0 px-2 text-xs text-primary" onClick={() => setSimulationChannelId(channel.id)}>
            <Loader2 className="h-3.5 w-3.5 animate-spin" />
            {simulationStopping ? '正在停止模拟' : '模拟录制中'}
          </Button>
        )}
        <TooltipProvider>
          <Tooltip>
            <TooltipTrigger asChild>
              <Button
                size="icon"
                variant="ghost"
                className="h-8 w-8"
                disabled={checking || hasChanged || scanning || scanUnavailable}
                onClick={() => void runProbe([channel.id])}
              >
                {checking ? <Loader2 className="h-4 w-4 animate-spin" /> : <Activity className="h-4 w-4" />}
                <span className="sr-only">检测</span>
              </Button>
            </TooltipTrigger>
            <TooltipContent>
              <p>{scanning ? '检测进行中' : hasChanged ? '请先保存频道修改' : '检测频道'}</p>
            </TooltipContent>
          </Tooltip>
        </TooltipProvider>
        <TooltipProvider>
          <Tooltip>
            <TooltipTrigger asChild>
              <Button
                size="icon"
                variant={hasChanged ? 'default' : 'ghost'}
                className={cn('h-8 w-8', hasChanged ? 'text-primary-foreground' : 'text-muted-foreground hover:text-foreground')}
                disabled={!hasChanged}
                onClick={() => onSave(channel.id)}
                title="保存修改"
                aria-label="保存修改"
              >
                <Save className="h-4 w-4" />
                <span className="sr-only">保存修改</span>
              </Button>
            </TooltipTrigger>
            <TooltipContent>
              <p>保存修改</p>
            </TooltipContent>
          </Tooltip>
        </TooltipProvider>
        {canPlayChannel(channel) && (
          <PlayLinkMenu
            path={channelPlayPath(channel.id)}
            name={channel.name}
            disabled={hasChanged}
          />
        )}
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <Button size="icon" variant="ghost" className="h-8 w-8" aria-label={`更多操作 ${channel.name}`} title="更多操作">
              <MoreHorizontal className="h-4 w-4" />
              <span className="sr-only">更多操作</span>
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" className="w-44">
            <DropdownMenuItem
              disabled={!probes[channel.id] || checking}
              onSelect={() => setDetailChannelId(channel.id)}
            >
              <Info className="mr-2 h-4 w-4" />
              检测详情
            </DropdownMenuItem>
            <DropdownMenuItem
              disabled={hasChanged}
              onSelect={() => setSimulationChannelId(channel.id)}
            >
              <FlaskConical className="mr-2 h-4 w-4" />
              模拟录制
            </DropdownMenuItem>
            {recordingSourceAvailable && (
              <DropdownMenuItem
                disabled={hasChanged}
                onSelect={() => setRecordingChannelId(channel.id)}
              >
                <CircleDot className="mr-2 h-4 w-4" />
                新建录制任务
              </DropdownMenuItem>
            )}
            <DropdownMenuSeparator />
            <DropdownMenuItem
              className="text-destructive focus:text-destructive"
              onSelect={() => setDeleteTarget(channel)}
            >
              <Trash2 className="mr-2 h-4 w-4" />
              删除频道
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    )
  }

  return (
    <div className="flex min-h-0 flex-col gap-4 sm:gap-5 lg:h-[calc(100dvh-6.5rem)]">
      <PageHeader
        title="频道配置"
        description="维护频道名称、分组与地址，检测可访问性与编码信息，并可直接预览或新建录制任务。"
        actions={(
          <>
            <Button variant="outline" asChild className="flex-1 sm:flex-none">
              <Link to="/channels/import">
                <FileUp className="h-4 w-4" />
                导入 M3U
              </Link>
            </Button>
            <Button onClick={() => setAddOpen(true)} className="flex-1 sm:flex-none">
              <Plus className="h-4 w-4" />
              添加频道
            </Button>
          </>
        )}
      />
      <Card className="flex flex-col overflow-hidden lg:min-h-0 lg:flex-1">
        <CardHeader className="shrink-0 space-y-3 border-b border-border bg-surface p-3 sm:p-4">
            <div className="flex flex-wrap items-center gap-2">
                <div className="flex flex-wrap items-center gap-1 text-xs">
                    {snapshot && (Object.keys(probeLabels) as ProbeFilter[]).map(status => {
                      if (status === 'checking' && !scanning && probeFilter !== status) return null
                      return (
                        <button key={status} type="button" aria-pressed={probeFilter === status}
                          onClick={() => setProbeFilter(status)}
                          className={cn('rounded-md px-2.5 py-1.5 tabular-nums transition-colors hover:bg-muted',
                            probeFilter === status && 'bg-background font-semibold shadow-sm ring-1 ring-inset ring-border',
                            status === 'accessible' && 'text-success',
                            status === 'offline' && 'text-destructive')}>
                          {probeLabels[status]} {probeSummary[status]}
                        </button>
                      )
                    })}
                    {!synced && <span className="text-muted-foreground">正在同步检测状态…</span>}
                    {scanning && probeProgress && (
                        <span className="flex items-center gap-1 text-primary">
                            <Loader2 className="h-3 w-3 animate-spin" />
                            {probeProgress.stopping ? '正在停止检测' : '检测中'} {probeProgress.done}/{probeProgress.total}
                        </span>
                    )}
                </div>
                {!scanning && invalidChannels.length > 0 && (
                  <Button size="sm" variant="outline" className="h-8 text-xs" disabled={scanUnavailable}
                    onClick={() => probeChannels(invalidChannels)}>重测异常 ({invalidChannels.length})</Button>
                )}
                {snapshot && !scanning && uncheckedChannels.length > 0 && (
                  <Button size="sm" variant="outline" className="h-8 text-xs" disabled={scanUnavailable}
                    onClick={() => probeChannels(uncheckedChannels)}>检测未测项 ({uncheckedChannels.length})</Button>
                )}
                <div className="ml-auto">
                  <TableLayoutMenu layout={layout} />
                </div>
            </div>
            <div className="flex flex-wrap items-center gap-2">
                <Input
                    type="search"
                    aria-label="搜索频道"
                    placeholder="搜索频道名称或地址"
                    className="h-9 w-full sm:w-56"
                    value={channelSearch}
                    onChange={(event) => setChannelSearch(event.target.value)}
                />
                <DropdownMenu>
                    <DropdownMenuTrigger asChild>
                        <Button size="sm" variant="outline" className="sm:hidden">
                            <MoreHorizontal className="mr-2 h-4 w-4" />
                            更多
                        </Button>
                    </DropdownMenuTrigger>
                    <DropdownMenuContent align="end">
                        <DropdownMenuSub>
                            <DropdownMenuSubTrigger disabled={channels.length === 0}>
                                <FileDown className="mr-2 h-4 w-4" />
                                导出全部频道
                            </DropdownMenuSubTrigger>
                            <DropdownMenuSubContent>
                                <DropdownMenuItem onSelect={() => exportChannels(channels, '全部频道', 'proxy')}>代理播放地址</DropdownMenuItem>
                                <DropdownMenuItem onSelect={() => exportChannels(channels, '全部频道', 'original')}>原始频道地址</DropdownMenuItem>
                            </DropdownMenuSubContent>
                        </DropdownMenuSub>
                        {hasFilters && (
                            <DropdownMenuSub>
                                <DropdownMenuSubTrigger disabled={filteredChannels.length === 0}>
                                    <FileDown className="mr-2 h-4 w-4" />
                                    导出当前筛选
                                </DropdownMenuSubTrigger>
                                <DropdownMenuSubContent>
                                    <DropdownMenuItem onSelect={() => exportFiltered('proxy')}>代理播放地址</DropdownMenuItem>
                                    <DropdownMenuItem onSelect={() => exportFiltered('original')}>原始频道地址</DropdownMenuItem>
                                </DropdownMenuSubContent>
                            </DropdownMenuSub>
                        )}
                        {selectedCount > 0 && (
                            <DropdownMenuSub>
                                <DropdownMenuSubTrigger>
                                    <FileDown className="mr-2 h-4 w-4" />
                                    导出选中频道
                                </DropdownMenuSubTrigger>
                                <DropdownMenuSubContent>
                                    <DropdownMenuItem onSelect={() => exportChannels(selectedChannels, '选中频道', 'proxy')}>代理播放地址</DropdownMenuItem>
                                    <DropdownMenuItem onSelect={() => exportChannels(selectedChannels, '选中频道', 'original')}>原始频道地址</DropdownMenuItem>
                                </DropdownMenuSubContent>
                            </DropdownMenuSub>
                        )}
                        <DropdownMenuItem disabled={scanning} onSelect={openGroupManager}>
                            <Tags className="mr-2 h-4 w-4" />
                            管理分组
                        </DropdownMenuItem>
                        {invalidChannels.length > 0 && (
                            <DropdownMenuItem
                                disabled={scanning}
                                className="text-destructive focus:text-destructive"
                                onSelect={() => setRemoveInvalidOpen(true)}
                            >
                                <Trash2 className="mr-2 h-4 w-4" />
                                移除失效 ({invalidChannels.length})
                            </DropdownMenuItem>
                        )}
                    </DropdownMenuContent>
                </DropdownMenu>
                <DropdownMenu>
                    <DropdownMenuTrigger asChild>
                        <Button size="sm" variant="outline" className="hidden sm:inline-flex" disabled={channels.length === 0}>
                            <FileDown className="mr-2 h-4 w-4" />
                            导出 M3U
                        </Button>
                    </DropdownMenuTrigger>
                    <DropdownMenuContent align="end">
                        <DropdownMenuSub>
                            <DropdownMenuSubTrigger disabled={channels.length === 0}>全部频道</DropdownMenuSubTrigger>
                            <DropdownMenuSubContent>
                                <DropdownMenuItem onSelect={() => exportChannels(channels, '全部频道', 'proxy')}>代理播放地址</DropdownMenuItem>
                                <DropdownMenuItem onSelect={() => exportChannels(channels, '全部频道', 'original')}>原始频道地址</DropdownMenuItem>
                            </DropdownMenuSubContent>
                        </DropdownMenuSub>
                        {hasFilters && (
                            <DropdownMenuSub>
                                <DropdownMenuSubTrigger disabled={filteredChannels.length === 0}>当前筛选</DropdownMenuSubTrigger>
                                <DropdownMenuSubContent>
                                    <DropdownMenuItem onSelect={() => exportFiltered('proxy')}>代理播放地址</DropdownMenuItem>
                                    <DropdownMenuItem onSelect={() => exportFiltered('original')}>原始频道地址</DropdownMenuItem>
                                </DropdownMenuSubContent>
                            </DropdownMenuSub>
                        )}
                        {selectedCount > 0 && (
                            <DropdownMenuSub>
                                <DropdownMenuSubTrigger>选中频道</DropdownMenuSubTrigger>
                                <DropdownMenuSubContent>
                                    <DropdownMenuItem onSelect={() => exportChannels(selectedChannels, '选中频道', 'proxy')}>代理播放地址</DropdownMenuItem>
                                    <DropdownMenuItem onSelect={() => exportChannels(selectedChannels, '选中频道', 'original')}>原始频道地址</DropdownMenuItem>
                                </DropdownMenuSubContent>
                            </DropdownMenuSub>
                        )}
                    </DropdownMenuContent>
                </DropdownMenu>
                <Select value={groupFilter} onValueChange={setGroupFilter}>
                    <SelectTrigger className="h-8 w-[120px] text-xs sm:w-[140px]" aria-label="按分组筛选">
                        <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                        <SelectItem value={ALL_GROUPS}>全部分组</SelectItem>
                        {groupOptions.map((group) => (
                            <SelectItem key={group} value={group}>{group}</SelectItem>
                        ))}
                        <SelectItem value={UNGROUPED}>未分组</SelectItem>
                    </SelectContent>
                </Select>
                <Popover>
                  <PopoverTrigger asChild>
                    <Button variant="outline" size="sm">更多筛选{extraFilterCount > 0 && ` (${extraFilterCount})`}</Button>
                  </PopoverTrigger>
                  <PopoverContent className="w-64 space-y-3" align="end">
                    {[
                      { label: '协议', options: filterOptions.protocols, value: protocol, set: setProtocol },
                      { label: '视频编码', options: filterOptions.codecs, value: codec, set: setCodec },
                      { label: '分辨率', options: filterOptions.resolutions, value: resolution, set: setResolution },
                    ].map(({ label, options, value, set }) => (
                      <div key={label} className="flex items-center justify-between gap-2 text-sm">
                        <span>{label}</span>
                        <Select
                          value={value || ALL_FILTER_VALUE}
                          onValueChange={next => set(next === ALL_FILTER_VALUE ? '' : next)}
                          disabled={!value && !options.length}
                        >
                          <SelectTrigger aria-label={label} className="h-8 w-36 text-xs">
                            <SelectValue placeholder="全部" />
                          </SelectTrigger>
                          <SelectContent>
                            <SelectItem value={ALL_FILTER_VALUE}>{options.length || value ? '全部' : '暂无检测数据'}</SelectItem>
                            {value && !options.includes(value) && <SelectItem value={value}>{value}</SelectItem>}
                            {options.map(option => <SelectItem key={option} value={option}>{option}</SelectItem>)}
                          </SelectContent>
                        </Select>
                      </div>
                    ))}
                    {!filterOptions.resolutions.length && (
                      <p className="text-xs text-muted-foreground">当前检测结果未提供分辨率。</p>
                    )}
                  </PopoverContent>
                </Popover>
                {hasFilters && <Button variant="ghost" size="sm" onClick={resetFilters}>重置筛选</Button>}
                <Button size="sm" variant="outline" className="hidden sm:inline-flex" onClick={openGroupManager} disabled={scanning}>
                    <Tags className="mr-2 h-4 w-4" />
                    管理分组
                </Button>
                {invalidChannels.length > 0 && (
                    <Button
                        size="sm"
                        variant="outline"
                        className="hidden text-destructive hover:text-destructive sm:inline-flex"
                        onClick={() => setRemoveInvalidOpen(true)}
                        disabled={scanning}
                    >
                        <Trash2 className="mr-2 h-4 w-4" />
                        移除失效 ({invalidChannels.length})
                    </Button>
                )}
                <Popover open={probeSettingsOpen} onOpenChange={setProbeSettingsOpen}>
                    <PopoverTrigger asChild>
                        <Button size="sm" variant="outline">
                            <Settings2 className="mr-2 h-4 w-4" />
                            检测设置
                        </Button>
                    </PopoverTrigger>
                    <PopoverContent align="end" className="w-64 space-y-3">
                        <div className="text-sm font-medium">检测设置</div>
                        <div className="space-y-1.5">
                            <label htmlFor="probe-concurrency" className="text-xs text-muted-foreground">
                                并行数量（1-10）
                            </label>
                            <Input
                                id="probe-concurrency"
                                type="number"
                                min={1}
                                max={10}
                                className="h-8"
                                value={probeConcurrency}
                                onChange={(event) => setProbeConcurrency(clampProbeSetting(Number(event.target.value) || 1, 1, 10))}
                            />
                        </div>
                        <div className="space-y-1.5">
                            <label htmlFor="probe-retries" className="text-xs text-muted-foreground">
                                失败重试次数（0-5）
                            </label>
                            <Input
                                id="probe-retries"
                                type="number"
                                min={0}
                                max={5}
                                className="h-8"
                                value={probeRetries}
                                onChange={(event) => setProbeRetries(clampProbeSetting(Number(event.target.value) || 0, 0, 5))}
                            />
                        </div>
                        <p className="text-[11px] leading-relaxed text-muted-foreground">
                            仅对不可访问的频道重试，每次采样约 5 秒。设置保存在当前浏览器。
                        </p>
                    </PopoverContent>
                </Popover>
                {scanning ? (
                    <Button
                        size="sm"
                        variant="outline"
                        className="text-destructive hover:text-destructive"
                        onClick={() => void stopProbe()}
                        disabled={scanUnavailable || probeProgress.stopping}
                    >
                        <Square className="mr-2 h-4 w-4" />
                        停止检测
                    </Button>
                ) : (
                    <Button
                        size="sm"
                        onClick={() => probeChannels(filteredChannels)}
                        disabled={filteredChannels.length === 0 || scanUnavailable}
                    >
                        <Activity className="mr-2 h-4 w-4" />
                        {hasFilters ? `检测筛选 (${filteredChannels.length})` : '检测全部'}
                    </Button>
                )}
            </div>
        </CardHeader>
        <CardContent className="flex flex-col p-0 lg:min-h-0 lg:flex-1">
            <div className={cn(
                'shrink-0 flex-wrap items-center justify-between gap-2 border-b border-border bg-surface px-4 py-2',
                selectedCount === 0 ? 'hidden' : 'flex',
            )}>
                <div className="flex items-center gap-3">
                    <label className="flex items-center gap-2 text-xs text-muted-foreground lg:hidden">
                        <input
                            type="checkbox"
                            className="h-4 w-4 accent-primary"
                            checked={allSelected}
                            ref={(input) => {
                                if (input) input.indeterminate = someSelected
                            }}
                            onChange={toggleAllChannels}
                            aria-label="全选当前列表频道"
                        />
                        全选
                    </label>
                    <span className="text-xs text-muted-foreground">
                        已选 <span className="font-medium text-foreground">{selectedCount}</span> 个频道
                    </span>
                </div>
                <div className="flex flex-wrap items-center gap-2">
                    <Button size="sm" onClick={openBatchRecording} disabled={selectedCount === 0}>
                        <CircleDot className="mr-2 h-4 w-4" />
                        批量添加任务
                    </Button>
                    <Button
                        size="sm"
                        variant="outline"
                        onClick={() => probeChannels(selectedChannels)}
                        disabled={selectedCount === 0 || scanning || scanUnavailable}
                    >
                        <Activity className="mr-2 h-4 w-4" />
                        检测选中
                    </Button>
                    <Button
                        size="sm"
                        variant="outline"
                        onClick={() => {
                            setBulkGroupValue(groupFilter !== ALL_GROUPS && groupFilter !== UNGROUPED ? groupFilter : UNGROUPED)
                            setBulkGroupNewName('')
                            setBulkGroupOpen(true)
                        }}
                        disabled={selectedCount === 0 || scanning}
                    >
                        <Tags className="mr-2 h-4 w-4" />
                        设置分组
                    </Button>
                    <Button
                        size="sm"
                        variant="outline"
                        className="text-destructive hover:text-destructive"
                        onClick={() => setBulkDeleteOpen(true)}
                        disabled={selectedCount === 0 || scanning}
                    >
                        <Trash2 className="mr-2 h-4 w-4" />
                        删除选中
                    </Button>
                    <Button
                        size="sm"
                        variant="ghost"
                        onClick={() => setSelectedChannelIds(new Set())}
                        disabled={selectedCount === 0}
                    >
                        取消选择
                    </Button>
                </div>
            </div>
            {selectedCount === 0 && filteredChannels.length > 0 && (
                <div className="flex items-center justify-between border-b bg-muted/20 px-4 py-2 lg:hidden">
                    <label className="flex items-center gap-2 text-xs text-muted-foreground">
                        <input
                            type="checkbox"
                            className="h-4 w-4 accent-primary"
                            checked={allSelected}
                            ref={(input) => {
                                if (input) input.indeterminate = someSelected
                            }}
                            onChange={toggleAllChannels}
                            aria-label="全选当前列表频道"
                        />
                        全选当前列表
                    </label>
                    <span className="text-xs text-muted-foreground">共 {filteredChannels.length} 个</span>
                </div>
            )}
            <div className="hidden min-h-0 rounded-md lg:block lg:flex-1">
                <ResizableTable
                    ref={tableRef}
                    layout={layout}
                    containerClassName="max-h-[60vh] overscroll-contain lg:max-h-none lg:h-full"
                >
                    <TableHeader className="[&_th]:sticky [&_th]:top-0 [&_th]:z-10 [&_th]:border-b [&_th]:bg-surface">
                        <TableRow>
                            <TableHead>
                                <input
                                    type="checkbox"
                                    className="h-4 w-4 accent-primary"
                                    checked={allSelected}
                                    ref={(input) => {
                                        if (input) input.indeterminate = someSelected
                                    }}
                                    onChange={toggleAllChannels}
                                    aria-label="全选当前列表频道"
                                />
                            </TableHead>
                            <ResizableTableHead columnId="id" />
                            <ResizableTableHead columnId="name" />
                            <ResizableTableHead columnId="group" />
                            <ResizableTableHead columnId="protocol" />
                            <ResizableTableHead columnId="url" />
                            <ResizableTableHead columnId="probe" />
                            <TableHead className="right-0 !z-20 text-right shadow-[-1px_0_hsl(var(--border))]">操作</TableHead>
                        </TableRow>
                    </TableHeader>
                    <TableBody>
                        {filteredChannels.length === 0 ? (
                            <TableRow>
                                <TableCell colSpan={layout.visibleColumns.length} className="h-24 text-center">
                                    {channels.length === 0 ? '暂无频道' : '没有符合条件的频道'}
                                </TableCell>
                            </TableRow>
                        ) : (
                            <>
                            {tablePaddingTop > 0 && (
                                <tr aria-hidden="true"><td colSpan={layout.visibleColumns.length} style={{ height: tablePaddingTop, padding: 0 }} /></tr>
                            )}
                            {tableItems.map((virtualItem) => {
                                const channel = filteredChannels[virtualItem.index]
                                if (!channel) return null
                                const draft = drafts[channel.id] ?? {
                                    name: channel.name,
                                    url: channel.url,
                                    group: channel.group ?? '',
                                }
                                const rowGroups = draft.group && !groupOptions.includes(draft.group)
                                    ? [...groupOptions, draft.group].sort((left, right) => left.localeCompare(right, 'zh-CN'))
                                    : groupOptions
                                const hasChanged = hasChannelChanges(channel, draft)
                                const probe = probes[channel.id]
                                const checking = probingIds.has(channel.id)
                                const simulation = simulations[channel.id]
                                const simulationActive = simulation?.status === 'running' || simulation?.status === 'stopping'
                                const selected = selectedChannelIds.has(channel.id)
                                
                                return (
                                    <TableRow
                                        key={channel.id}
                                        data-index={virtualItem.index}
                                        ref={tableVirtualizer.measureElement}
                                        data-state={selected ? 'selected' : undefined}
                                        className="group"
                                    >
                                        <TableCell className="py-2">
                                            <input
                                                type="checkbox"
                                                className="h-4 w-4 accent-primary"
                                                checked={selected}
                                                onChange={() => toggleChannelSelection(channel.id)}
                                                aria-label={`选择频道 ${channel.name}`}
                                            />
                                        </TableCell>
                                        <TableCell className="py-2 font-mono text-xs text-muted-foreground">{channel.id}</TableCell>
                                        <TableCell className="py-2">
                                            <div className="flex min-w-0 items-center gap-2">
                                                <ChannelLogo name={draft.name || channel.name} className="h-8 w-14" />
                                                <Input
                                                    value={draft.name}
                                                    aria-label={`频道名称 ${channel.name}`}
                                                    onChange={(e) => setDrafts(prev => ({
                                                        ...prev,
                                                        [channel.id]: { ...draft, name: e.target.value }
                                                    }))}
                                                    className="h-8 min-w-0 flex-1 !border-transparent !bg-transparent px-2 text-[13px] font-medium hover:!border-input focus-visible:!border-primary focus-visible:!bg-background"
                                                />
                                            </div>
                                        </TableCell>
                                        <ResizableTableCell columnId="group" className="py-2">
                                            <Select
                                                value={draft.group || UNGROUPED}
                                                onValueChange={(value) => {
                                                    if (value === NEW_GROUP_VALUE) {
                                                        setNewGroupName('')
                                                        setNewGroupForAdd(false)
                                                        setNewGroupChannelId(channel.id)
                                                        return
                                                    }
                                                    setDrafts(prev => ({
                                                        ...prev,
                                                        [channel.id]: { ...draft, group: value === UNGROUPED ? '' : value }
                                                    }))
                                                }}
                                            >
                                                <SelectTrigger
                                                    className="h-8 w-full !border-transparent !bg-transparent px-2 text-xs hover:!border-input data-[state=open]:!border-primary data-[state=open]:!bg-background [&>span]:min-w-0 [&>span]:truncate [&>svg]:shrink-0"
                                                    aria-label={`设置分组 ${channel.name}`}
                                                >
                                                    <SelectValue placeholder="未分组" />
                                                </SelectTrigger>
                                                <SelectContent>
                                                    <SelectItem value={UNGROUPED}>未分组</SelectItem>
                                                    {rowGroups.map((group) => (
                                                        <SelectItem key={group} value={group}>{group}</SelectItem>
                                                    ))}
                                                    <SelectItem value={NEW_GROUP_VALUE}>新建分组…</SelectItem>
                                                </SelectContent>
                                            </Select>
                                        </ResizableTableCell>
                                        <ResizableTableCell columnId="protocol" className="py-2">
                                            <ChannelProtocolBadge url={draft.url} />
                                        </ResizableTableCell>
                                        <ResizableTableCell columnId="url" className="py-2">
                                            <Input
                                                value={draft.url}
                                                aria-label={`频道地址 ${channel.name}`}
                                                onChange={(e) => setDrafts(prev => ({
                                                    ...prev,
                                                    [channel.id]: { ...draft, url: e.target.value }
                                                }))}
                                                className="h-8 font-mono text-xs !border-transparent !bg-transparent px-2 text-foreground/80 hover:!border-input focus-visible:!border-primary focus-visible:!bg-background"
                                            />
                                        </ResizableTableCell>
                                        <ResizableTableCell columnId="probe" className="py-2">
                                            {renderProbeStatus(probe, checking, 'table')}
                                        </ResizableTableCell>
                                        <TableCell className="sticky right-0 z-[1] bg-inherit text-right py-2 shadow-[-1px_0_hsl(var(--border))] [&>div]:justify-end">
                                            {renderChannelActions(channel, {
                                                hasChanged,
                                                checking,
                                                simulationActive,
                                                simulationStopping: simulation?.status === 'stopping',
                                                wrap: true,
                                            })}
                                        </TableCell>
                                    </TableRow>
                                )
                            })}
                            {tablePaddingBottom > 0 && (
                                <tr aria-hidden="true"><td colSpan={layout.visibleColumns.length} style={{ height: tablePaddingBottom, padding: 0 }} /></tr>
                            )}
                            </>
                        )}
                    </TableBody>
                </ResizableTable>
            </div>
            <div ref={cardScrollRef} className="h-[60dvh] overflow-y-auto overscroll-contain lg:hidden">
                {filteredChannels.length === 0 ? (
                    <div className="flex h-24 items-center justify-center px-4 text-center text-sm text-muted-foreground">
                        {channels.length === 0 ? '暂无频道' : '没有符合条件的频道'}
                    </div>
                ) : (
                    <div className="relative" style={{ height: cardVirtualizer.getTotalSize() }}>
                        {cardVirtualizer.getVirtualItems().map((virtualItem) => {
                        const channel = filteredChannels[virtualItem.index]
                        if (!channel) return null
                        const draft = drafts[channel.id] ?? {
                            name: channel.name,
                            url: channel.url,
                            group: channel.group ?? '',
                        }
                        const rowGroups = draft.group && !groupOptions.includes(draft.group)
                            ? [...groupOptions, draft.group].sort((left, right) => left.localeCompare(right, 'zh-CN'))
                            : groupOptions
                        const hasChanged = hasChannelChanges(channel, draft)
                        const probe = probes[channel.id]
                        const checking = probingIds.has(channel.id)
                        const simulation = simulations[channel.id]
                        const simulationActive = simulation?.status === 'running' || simulation?.status === 'stopping'
                        const selected = selectedChannelIds.has(channel.id)

                        return (
                            <div
                                key={channel.id}
                                data-index={virtualItem.index}
                                ref={cardVirtualizer.measureElement}
                                className={cn('absolute left-0 top-0 w-full space-y-3 border-b p-4', selected && 'bg-primary/5')}
                                style={{ transform: `translateY(${virtualItem.start}px)` }}
                            >
                                <div className="flex items-start gap-3">
                                    <input
                                        type="checkbox"
                                        className="mt-1.5 h-4 w-4 shrink-0 accent-primary"
                                        checked={selected}
                                        onChange={() => toggleChannelSelection(channel.id)}
                                        aria-label={`选择频道 ${channel.name}`}
                                    />
                                    <div className="min-w-0 flex-1 space-y-2">
                                        <div className="flex flex-wrap items-center gap-2">
                                            <span className="font-mono text-[11px] text-muted-foreground">#{channel.id}</span>
                                            <ChannelProtocolBadge url={draft.url} />
                                            {hasChanged && <span className="rounded bg-warning/10 px-1.5 py-0.5 text-[10px] font-medium text-warning">未保存</span>}
                                            {selected && <span className="text-[11px] text-primary">已选择</span>}
                                        </div>
                                        <div className="flex items-center gap-2">
                                            <ChannelLogo name={draft.name || channel.name} className="h-10 w-16" />
                                            <Input
                                                value={draft.name}
                                                onChange={(e) => setDrafts(prev => ({
                                                    ...prev,
                                                    [channel.id]: { ...draft, name: e.target.value }
                                                }))}
                                                className="h-9 min-w-0 flex-1 font-medium"
                                                aria-label={`频道名称 ${channel.name}`}
                                            />
                                        </div>
                                        <Select
                                            value={draft.group || UNGROUPED}
                                            onValueChange={(value) => {
                                                if (value === NEW_GROUP_VALUE) {
                                                    setNewGroupName('')
                                                    setNewGroupForAdd(false)
                                                    setNewGroupChannelId(channel.id)
                                                    return
                                                }
                                                setDrafts(prev => ({
                                                    ...prev,
                                                    [channel.id]: { ...draft, group: value === UNGROUPED ? '' : value }
                                                }))
                                            }}
                                        >
                                            <SelectTrigger className="h-8 w-full text-xs" aria-label={`设置分组 ${channel.name}`}>
                                                <SelectValue placeholder="未分组" />
                                            </SelectTrigger>
                                            <SelectContent>
                                                <SelectItem value={UNGROUPED}>未分组</SelectItem>
                                                {rowGroups.map((group) => (
                                                    <SelectItem key={group} value={group}>{group}</SelectItem>
                                                ))}
                                                <SelectItem value={NEW_GROUP_VALUE}>新建分组…</SelectItem>
                                            </SelectContent>
                                        </Select>
                                        <Input
                                            value={draft.url}
                                            onChange={(e) => setDrafts(prev => ({
                                                ...prev,
                                                [channel.id]: { ...draft, url: e.target.value }
                                            }))}
                                            className="h-8 font-mono text-xs"
                                            aria-label={`频道地址 ${channel.name}`}
                                        />
                                        {renderProbeStatus(probe, checking)}
                                        <div className="border-t pt-2">
                                            {renderChannelActions(channel, {
                                                hasChanged,
                                                checking,
                                                simulationActive,
                                                simulationStopping: simulation?.status === 'stopping',
                                                wrap: true,
                                                showUnsaved: false,
                                            })}
                                        </div>
                                    </div>
                                </div>
                            </div>
                        )
                        })}
                    </div>
                )}
            </div>
        </CardContent>
      </Card>

      <Dialog
        open={newGroupChannelId !== null || newGroupForAdd}
        onOpenChange={(open) => {
          if (!open) {
            closeNewGroupDialog()
          }
        }}
      >
        <DialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[420px]">
          <DialogHeader>
            <DialogTitle>新建分组</DialogTitle>
            <DialogDescription>
              {newGroupForAdd ? '输入新分组名称后，将作为当前频道的分组。' : '输入新分组名称后，保存该行即可生效。'}
            </DialogDescription>
          </DialogHeader>
          <form
            onSubmit={(event) => {
              event.preventDefault()
              confirmNewGroup()
            }}
            className="space-y-4"
          >
            <Input
              autoFocus
              autoComplete="off"
              value={newGroupName}
              onChange={(event) => setNewGroupName(event.target.value)}
              placeholder="新分组名称"
            />
            <DialogFooter className="gap-2 sm:gap-0">
              <Button type="button" variant="outline" onClick={closeNewGroupDialog}>
                取消
              </Button>
              <Button type="submit">确定</Button>
            </DialogFooter>
          </form>
        </DialogContent>
      </Dialog>

      <Dialog open={bulkGroupOpen} onOpenChange={setBulkGroupOpen}>
        <DialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[440px]">
          <DialogHeader>
            <DialogTitle>设置分组</DialogTitle>
            <DialogDescription>为选中的 {selectedCount} 个频道设置分组。</DialogDescription>
          </DialogHeader>
          <div className="space-y-3">
            <div className="space-y-1.5">
              <label className="text-xs text-muted-foreground">选择已有分组</label>
              <Select value={bulkGroupValue} onValueChange={setBulkGroupValue}>
                <SelectTrigger className="h-9">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={UNGROUPED}>未分组</SelectItem>
                  {groupOptions.map((group) => (
                    <SelectItem key={group} value={group}>{group}</SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </div>
            <div className="space-y-1.5">
              <label className="text-xs text-muted-foreground">或输入新分组名称（优先）</label>
              <Input
                value={bulkGroupNewName}
                onChange={(event) => setBulkGroupNewName(event.target.value)}
                placeholder="留空则使用上方选择"
                autoComplete="off"
              />
            </div>
          </div>
          <DialogFooter className="gap-2 sm:gap-0">
            <Button variant="outline" onClick={() => setBulkGroupOpen(false)} disabled={groupSubmitting}>
              取消
            </Button>
            <Button onClick={() => void onBulkGroupApply()} disabled={groupSubmitting || selectedCount === 0}>
              {groupSubmitting ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Tags className="mr-2 h-4 w-4" />}
              应用
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      <Dialog open={groupManagerOpen} onOpenChange={setGroupManagerOpen}>
        <DialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[560px]">
          <DialogHeader>
            <DialogTitle>管理分组</DialogTitle>
            <DialogDescription>重命名会同步更新该组所有频道；删除后频道归入未分组。</DialogDescription>
          </DialogHeader>
          <div className="max-h-[55vh] space-y-3 overflow-y-auto p-1.5">
            {groupStats.length === 0 ? (
              <p className="py-4 text-center text-sm text-muted-foreground">暂无分组</p>
            ) : groupStats.map(([group, count]) => (
              <div key={group} className="flex items-center gap-2">
                <Input
                  value={renameDrafts[group] ?? group}
                  onChange={(event) => setRenameDrafts((previous) => ({
                    ...previous,
                    [group]: event.target.value,
                  }))}
                  className="h-8"
                  aria-label={`分组名称 ${group}`}
                  autoComplete="off"
                />
                <span className="w-14 shrink-0 text-right text-xs text-muted-foreground">{count} 个</span>
                <Button
                  size="icon"
                  variant="ghost"
                  className="h-8 w-8"
                  disabled={
                    groupSubmitting
                    || !(renameDrafts[group] ?? group).trim()
                    || (renameDrafts[group] ?? group).trim() === group
                  }
                  onClick={() => void onRenameGroup(group)}
                  title="保存重命名"
                >
                  <Save className="h-4 w-4" />
                </Button>
                <Button
                  size="icon"
                  variant="ghost"
                  className="h-8 w-8 text-destructive hover:text-destructive"
                  disabled={groupSubmitting}
                  onClick={() => setGroupDeleteTarget(group)}
                  title="删除分组"
                >
                  <Trash2 className="h-4 w-4" />
                </Button>
              </div>
            ))}
          </div>
          <p className="text-[11px] leading-relaxed text-muted-foreground">
            新建分组：在“添加频道”或“设置分组”时输入新名称。
          </p>
          <DialogFooter>
            <Button variant="outline" onClick={() => setGroupManagerOpen(false)}>
              关闭
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      <AlertDialog open={groupDeleteTarget !== null} onOpenChange={(open) => { if (!open) setGroupDeleteTarget(null) }}>
        <AlertDialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[440px]">
          <AlertDialogHeader>
            <AlertDialogTitle>删除分组？</AlertDialogTitle>
            <AlertDialogDescription>
              「{groupDeleteTarget}」下的 {groupStats.find(([group]) => group === groupDeleteTarget)?.[1] ?? 0} 个频道将归入未分组，此操作无法撤销。
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>取消</AlertDialogCancel>
            <AlertDialogAction className="bg-destructive hover:bg-destructive/90" onClick={() => void onDeleteGroup()}>
              删除分组
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <Dialog open={addOpen} onOpenChange={(open) => { setAddOpen(open); if (!open) form.reset() }}>
        <DialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[480px]">
          <DialogHeader>
            <DialogTitle>添加频道</DialogTitle>
            <DialogDescription>填写频道名称、分组和地址。</DialogDescription>
          </DialogHeader>
          <Form {...form}>
            <form onSubmit={form.handleSubmit(onAdd)} className="space-y-4">
              <FormField
                control={form.control}
                name="name"
                render={({ field }) => (
                  <FormItem>
                    <FormLabel>频道名称</FormLabel>
                    <FormControl>
                      <Input placeholder="输入频道名称" {...field} />
                    </FormControl>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="group"
                render={({ field }) => (
                  <FormItem>
                    <FormLabel>分组（可选）</FormLabel>
                    <Select
                      value={field.value || UNGROUPED}
                      onValueChange={(value) => {
                        if (value === NEW_GROUP_VALUE) {
                          setNewGroupName('')
                          setNewGroupChannelId(null)
                          setNewGroupForAdd(true)
                          return
                        }
                        field.onChange(value === UNGROUPED ? '' : value)
                      }}
                    >
                      <FormControl>
                        <SelectTrigger>
                          <SelectValue placeholder="未分组" />
                        </SelectTrigger>
                      </FormControl>
                      <SelectContent>
                        <SelectItem value={UNGROUPED}>未分组</SelectItem>
                        {addGroupOptions.map((group) => (
                          <SelectItem key={group} value={group}>{group}</SelectItem>
                        ))}
                        <SelectItem value={NEW_GROUP_VALUE}>新建分组…</SelectItem>
                      </SelectContent>
                    </Select>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="url"
                render={({ field }) => (
                  <FormItem>
                    <FormLabel className="flex items-center justify-between gap-2">
                      <span>频道地址</span>
                      {urlValue?.trim() ? <ChannelProtocolBadge url={urlValue} /> : null}
                    </FormLabel>
                    <FormControl>
                      <Input placeholder="rtsp://..." {...field} />
                    </FormControl>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <DialogFooter className="gap-2 sm:gap-0">
                <Button type="button" variant="outline" onClick={() => setAddOpen(false)}>
                  取消
                </Button>
                <Button type="submit">
                  <Plus className="mr-2 h-4 w-4" />
                  添加频道
                </Button>
              </DialogFooter>
            </form>
          </Form>
        </DialogContent>
      </Dialog>

      {simulationChannel && (
        <ChannelRecordingSimulationDialog
          channel={simulationChannel}
          update={simulations[simulationChannel.id]}
          hasChanges={hasChannelChanges(simulationChannel, drafts[simulationChannel.id])}
          synced={synced}
          onRefresh={refresh}
          onClose={() => setSimulationChannelId(null)}
        />
      )}

      {batchChannels.length > 0 && (
        <TaskFormDialog
          open
          onOpenChange={(open) => { if (!open) setBatchChannels([]) }}
          entry="channel"
          initialValues={{ channelId: batchChannels[0].id }}
          batch={{ channels: batchChannels, errors: batchErrors, submit: submitBatchRecording }}
        />
      )}

      {recordingChannelId !== null && (
        <TaskFormDialog
          open
          onOpenChange={(open) => { if (!open) setRecordingChannelId(null) }}
          entry="channel"
          initialValues={{ channelId: recordingChannelId }}
        />
      )}

      <Dialog open={detailChannelId !== null} onOpenChange={(open) => { if (!open) setDetailChannelId(null) }}>
        <DialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[520px]">
          <DialogHeader>
            <DialogTitle>检测详情</DialogTitle>
            <DialogDescription className="flex items-center gap-2">
              {selectedProbeChannel && (
                <ChannelLogo name={selectedProbeChannel.name} className="h-6 w-12" />
              )}
              <span>{selectedProbeChannel ? `${selectedProbeChannel.name} · 每次采样约 5 秒` : '暂无内容'}</span>
            </DialogDescription>
          </DialogHeader>

          {selectedProbeChannel && (
            <div className="space-y-4">
              {selectedProbeChecking ? (
                <div className="flex items-center gap-3 rounded-lg border bg-muted/40 p-3 text-sm">
                  <Loader2 className="h-4 w-4 animate-spin text-primary" />
                  <span>正在连接频道并采样…</span>
                </div>
              ) : selectedProbe?.accessible ? (
                <div className="flex items-start gap-3 rounded-lg border border-green-500/30 bg-green-500/10 p-3 text-sm text-green-700 dark:text-green-400">
                  <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0" />
                  <div>
                    <div className="font-medium">频道可访问</div>
                    <div className="mt-0.5 text-xs opacity-80">已获取 MPEG-TS 与音视频轨道信息。</div>
                  </div>
                </div>
              ) : (
                <div className="flex items-start gap-3 rounded-lg border border-red-500/30 bg-red-500/10 p-3 text-sm text-red-700 dark:text-red-400">
                  <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" />
                  <div>
                    <div className="font-medium">频道不可访问</div>
                    <div className="mt-0.5 text-xs opacity-80">{selectedProbe?.errorMessage ?? '未收到有效数据'}</div>
                  </div>
                </div>
              )}

              <div className="grid grid-cols-2 gap-3 text-sm">
                <div className="rounded-lg border p-3">
                  <div className="text-xs text-muted-foreground">视频编码</div>
                  <div className="mt-1 space-y-0.5 font-mono font-medium">
                    {selectedProbe?.videoTracks.length
                      ? selectedProbe.videoTracks.map((track) => <div key={track.pid}>{track.label}</div>)
                      : '—'}
                  </div>
                </div>
                <div className="rounded-lg border p-3">
                  <div className="text-xs text-muted-foreground">音频编码</div>
                  <div className="mt-1 space-y-0.5 font-mono font-medium">
                    {selectedProbe?.audioTracks.length
                      ? selectedProbe.audioTracks.map((track) => <div key={track.pid}>{track.label}</div>)
                      : '—'}
                  </div>
                </div>
                <div className="rounded-lg border p-3">
                  <div className="text-xs text-muted-foreground">分辨率</div>
                  <div className="mt-1 font-mono font-medium" title={selectedProbe?.resolution ? undefined : '部分编码或未包含关键帧信息的流可能无法解析分辨率'}>
                    {selectedProbe?.resolution || '—'}
                  </div>
                </div>
                {selectedProbe?.videoBitrateKbps != null || selectedProbe?.audioBitrateKbps != null ? (
                  <>
                    <div className="rounded-lg border p-3">
                      <div className="text-xs text-muted-foreground">视频码率</div>
                      <div className="mt-1 font-mono font-medium">{formatProbeVideoBitrate(selectedProbe?.videoBitrateKbps)}</div>
                    </div>
                    <div className="rounded-lg border p-3">
                      <div className="text-xs text-muted-foreground">音频码率</div>
                      <div className="mt-1 font-mono font-medium">{formatProbeAudioBitrate(selectedProbe?.audioBitrateKbps)}</div>
                    </div>
                  </>
                ) : (
                  <div className="rounded-lg border p-3">
                    <div className="text-xs text-muted-foreground">总码率</div>
                    <div className="mt-1 font-mono font-medium">{formatProbeBitrate(selectedProbe?.bitrateKbps)}</div>
                  </div>
                )}
                <div className="rounded-lg border p-3">
                  <div className="text-xs text-muted-foreground">探测耗时</div>
                  <div className="mt-1 font-mono font-medium">
                    {selectedProbe ? `${selectedProbe.elapsedSeconds.toFixed(1)} s` : '—'}
                  </div>
                </div>
              </div>

              {selectedProbe && !selectedProbe.accessible && (
                <div className="rounded-lg border border-amber-500/30 bg-amber-500/10 p-3 text-xs text-amber-700 dark:text-amber-400">
                  <div className="font-medium">排查建议</div>
                  <div className="mt-1">{probeErrorHint(selectedProbeChannel.url)}</div>
                </div>
              )}

              <div className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
                <span>上次检测：{selectedProbe ? formatDateTime(new Date(selectedProbe.checkedAt)) : '尚未检测'}</span>
                {selectedProbe && <span>尝试次数：{selectedProbe.attempts ?? 1}</span>}
              </div>
            </div>
          )}

          <DialogFooter>
            <Button type="button" variant="outline" onClick={() => setDetailChannelId(null)}>关闭</Button>
            <Button
              type="button"
              onClick={() => { if (selectedProbeChannel) void runProbe([selectedProbeChannel.id]) }}
              disabled={selectedProbeChecking || !selectedProbeChannel || scanning || scanUnavailable}
            >
              {selectedProbeChecking ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Activity className="mr-2 h-4 w-4" />}
              {selectedProbeChecking ? '检测中…' : '重新检测'}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      <AlertDialog open={removeInvalidOpen} onOpenChange={setRemoveInvalidOpen}>
        <AlertDialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[480px]">
          <AlertDialogHeader>
            <AlertDialogTitle>移除失效频道？</AlertDialogTitle>
            <AlertDialogDescription asChild>
              <div className="space-y-2">
                <p>将删除当前列表中 {invalidChannels.length} 个检测为不可访问的频道，可能会影响引用这些频道的任务。此操作无法撤销。</p>
                <div className="max-h-40 overflow-y-auto rounded-md border bg-muted/30 p-2 text-xs">
                  {invalidChannels.map((channel) => (
                    <div key={channel.id} className="truncate py-0.5">
                      <span className="mr-1 font-mono text-muted-foreground">#{channel.id}</span>
                      {channel.name}
                    </div>
                  ))}
                </div>
              </div>
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>取消</AlertDialogCancel>
            <AlertDialogAction
              onClick={() => void onRemoveInvalid()}
              className="bg-destructive hover:bg-destructive/90"
            >
              移除 {invalidChannels.length} 个频道
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <AlertDialog open={bulkDeleteOpen} onOpenChange={setBulkDeleteOpen}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>确认删除选中的频道？</AlertDialogTitle>
            <AlertDialogDescription>
              将删除 {selectedCount} 个频道配置，可能会影响引用这些频道的任务。此操作无法撤销。
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>取消</AlertDialogCancel>
            <AlertDialogAction
              onClick={() => void onBulkDelete()}
              className="bg-destructive hover:bg-destructive/90"
            >
              删除频道
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
      <AlertDialog open={deleteTarget !== null} onOpenChange={(open) => { if (!open) setDeleteTarget(null) }}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>确认删除该频道？</AlertDialogTitle>
            <AlertDialogDescription>
              {deleteTarget ? (
                <>将删除频道「<span className="font-medium text-foreground">{deleteTarget.name}</span>」（ID: {deleteTarget.id}）及其配置，可能会影响正在进行的任务。</>
              ) : '此操作将删除频道配置，可能会影响正在进行的任务。'}
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>取消</AlertDialogCancel>
            <AlertDialogAction
              onClick={() => {
                if (deleteTarget) void deleteChannel(deleteTarget.id)
                setDeleteTarget(null)
              }}
              className="bg-destructive hover:bg-destructive/90"
            >
              删除
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  )
}

export default ChannelsPage
