import { useEffect, useMemo, useRef, useState } from 'react'
import { useForm, useWatch } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import * as z from 'zod'
import { Check, ChevronsUpDown } from 'lucide-react'
import { useAppContext } from '../../app/context'
import type { ChannelConfig, CreateTaskPayload } from '../../types'
import { namesRelated } from '../epg/lib/recording'
import { ConflictWarning } from '../shared/ConflictWarning'
import ChannelLogo from '../shared/ChannelLogo'
import { useNow, useNowGetter } from '../shared/now-context'
import { formatChannelCodecSummaryLines } from '../shared/channel-probe'
import { formatBytes } from '../shared/format'
import { estimateDraftBytes, formatRemaining, readThresholdGiB, thresholdBytes } from '../shared/storage-forecast'
import { useStorageForecast } from '../shared/useStorageForecast'
import { getRecordingSourceMode, isDefinitelyLiveOnlySource, isHlsSource, isHuaweiRtspSource, isRtspSource } from '../shared/recording-source'
import {
  compareTaskTimes,
  getTaskCopyRtspOptions,
  hasChannelSourceKey,
  resolveTaskCopyChannel,
  serializeTaskFormTime,
  type TaskFormInitialValues,
  type TaskRtspOptions,
} from './task-form-values'
import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
import { cn } from '@/lib/utils'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import {
  Form,
  FormControl,
  FormDescription,
  FormField,
  FormItem,
  FormLabel,
  FormMessage,
} from '@/components/ui/form'
import { Input } from '@/components/ui/input'
import {
  Command,
  CommandEmpty,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
} from '@/components/ui/command'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { DateTimePicker } from '@/components/ui/date-time-picker'
import { Switch } from '@/components/ui/switch'

const taskFields = z.object({
  channelId: z.string().min(1, '请选择频道'),
  expectedChannelSourceKey: z.string().optional(),
  startTime: z.date({ message: '请选择开始时间' }),
  endTime: z.date({ message: '请选择结束时间' }),
  defaultStartIsNow: z.boolean(),
  startTimeManual: z.boolean(),
  endTimeManual: z.boolean(),
  prePaddingMinutes: z.number().min(0),
  postPaddingMinutes: z.number().min(0),
  taskName: z.string().optional(),
})

const taskSchema = taskFields.refine((data) => data.endTime > data.startTime, {
  message: '结束时间必须大于开始时间',
  path: ['endTime'],
})

const EPG_DEFAULT_PADDING_MINUTES = 20

type TaskFormValues = z.infer<typeof taskSchema>

function TaskDraftWarning({ buildPayload }: { buildPayload: (values: TaskFormValues) => CreateTaskPayload | CreateTaskPayload[] }) {
  const values = useWatch<TaskFormValues>()
  const parsed = taskFields.safeParse(values)
  if (!parsed.success) return null
  const draft = buildPayload(parsed.data)
  if (Array.isArray(draft)) {
    return parsed.data.endTime > parsed.data.startTime ? <ConflictWarning request={{ drafts: draft }} /> : null
  }
  if (compareTaskTimes(draft.endTime, draft.startTime) <= 0) return null
  return <ConflictWarning request={{ draft }} />
}

function TaskSpaceEstimate({ channels, lookback }: { channels: ChannelConfig[]; lookback: boolean }) {
  const [start, end] = useWatch<TaskFormValues, ['startTime', 'endTime']>({ name: ['startTime', 'endTime'] })
  const now = useNow().getTime()
  const { disk, rates, addedBytes, missing } = useStorageForecast(now, true)
  const [customGiB] = useState(readThresholdGiB)
  if (!start || !end || end <= start) return null

  const estimates = channels.map(channel => estimateDraftBytes(channel, start.getTime(), end.getTime(), now, lookback, rates))
  const known = estimates.filter(bytes => bytes !== null)
  const draft = known.length ? known.reduce((total, bytes) => total + bytes, 0) : null
  const partial = known.length < channels.length
  const remaining = disk ? disk.freeBytes - (addedBytes ?? 0) - (draft ?? 0) : null
  const warning = disk && remaining !== null && remaining < thresholdBytes(disk.totalBytes, customGiB)
  return (
    <p role="status" className={cn('text-xs leading-5 text-muted-foreground',
      warning && 'rounded-md bg-amber-500/10 px-3 py-2 text-amber-800 dark:text-amber-200')}>
      本次预计新增 {draft === null ? '未知（缺少同源码率）' : formatBytes(draft)}{draft !== null && partial && `（仅含 ${known.length} 个频道）`}。
      {disk && draft !== null && <>含未来 24 小时已有任务，预计{formatRemaining(remaining)}{(partial || missing > 0 || addedBytes === null) && '（部分估算）'}。</>}
      {!disk && '磁盘余量未知。'}
      {warning && <strong className="block font-medium">预计磁盘空间不足，可能影响录制，仍可提交任务。</strong>}
    </p>
  )
}

export default function TaskFormDialog({
  open,
  onOpenChange,
  initialValues,
  entry,
  batch,
  lookbackOnly = false,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  initialValues?: TaskFormInitialValues
  entry?: 'channel' | 'retry' | 'task'
  batch?: {
    channels: ChannelConfig[]
    errors: Map<number, string>
    submit: (drafts: CreateTaskPayload[]) => Promise<void>
  }
  /** 回看模式：排除明确仅支持直播的频道，其他源仍需用户确认支持回看。 */
  lookbackOnly?: boolean
}) {
  const { channels, channelProfiles, createTask, appConfig } = useAppContext()
  const getNow = useNowGetter()
  const selectableChannels = useMemo(
    () => lookbackOnly ? channels.filter((channel) => !isDefinitelyLiveOnlySource(channel.url)) : channels,
    [channels, lookbackOnly],
  )
  const fromEpg = initialValues != null && entry == null
  const epgChannelName = fromEpg ? initialValues.channelName : undefined
  const suggestedId = initialValues?.channelId
  const channelGroups = useMemo(() => {
    const matches: ChannelConfig[] = []
    const groups = new Map<string, typeof channels>()
    for (const channel of selectableChannels) {
      if (epgChannelName && namesRelated(channel.name, epgChannelName)) {
        if (channel.id === suggestedId) matches.unshift(channel)
        else matches.push(channel)
        continue
      }
      const group = channel.group?.trim() || '未分组'
      const items = groups.get(group)
      if (items) {
        items.push(channel)
      } else {
        groups.set(group, [channel])
      }
    }
    const sorted = [...groups.entries()].sort(([left], [right]) => {
      if (left === '未分组') return 1
      if (right === '未分组') return -1
      return left.localeCompare(right, 'zh-CN')
    })
    const sections = sorted.map(([group, items]) => ({ group, items }))
    return matches.length ? [{ group: null, items: matches }, ...sections] : sections
  }, [epgChannelName, suggestedId, selectableChannels])
  const [openCombobox, setOpenCombobox] = useState(false)
  const [preferRtspLive, setPreferRtspLive] = useState(false)
  const [allowRtspExtension, setAllowRtspExtension] = useState(false)
  const [copyRtspOverrides, setCopyRtspOverrides] = useState<TaskRtspOptions>({})
  const optionsInitialized = useRef(false)
  const copying = entry === 'task'

  const form = useForm<TaskFormValues>({
    // 复制任务的时间可能精确到 tick，按最终提交的 ISO 时间校验。
    resolver: zodResolver(copying ? taskFields : taskSchema),
    defaultValues: {
      taskName: '',
      defaultStartIsNow: false,
      startTimeManual: false,
      endTimeManual: false,
      prePaddingMinutes: EPG_DEFAULT_PADDING_MINUTES,
      postPaddingMinutes: EPG_DEFAULT_PADDING_MINUTES,
    },
  })
  const channelId = useWatch({ name: 'channelId', control: form.control })
  const expectedChannelSourceKey = useWatch({ name: 'expectedChannelSourceKey', control: form.control })
  const prePaddingMinutes =
    useWatch({ name: 'prePaddingMinutes', control: form.control }) ?? EPG_DEFAULT_PADDING_MINUTES
  const postPaddingMinutes =
    useWatch({ name: 'postPaddingMinutes', control: form.control }) ?? EPG_DEFAULT_PADDING_MINUTES
  const startTimeManual = useWatch({ name: 'startTimeManual', control: form.control }) ?? false
  const endTimeManual = useWatch({ name: 'endTimeManual', control: form.control }) ?? false
  const selectedChannel = copying
    ? resolveTaskCopyChannel(selectableChannels, channelId, expectedChannelSourceKey)
    : selectableChannels.find((channel) => String(channel.id) === channelId)
  const originalChannelLabel = initialValues?.channelId != null && initialValues.channelName
    ? `原频道 ${initialValues.channelId} - ${initialValues.channelName}`
    : '原频道'
  const copyChannelWarning = copying && !selectedChannel
    ? channelId
      ? '所选频道的录制源已变更或不可用，请重新选择并确认。'
      : hasChannelSourceKey(initialValues?.channelSourceKey)
        ? `${originalChannelLabel}的录制源已变更或不可用，请手动选择并确认。`
        : `旧任务缺少可核验的录制源（${originalChannelLabel}），请手动选择并确认。`
    : null
  const huaweiRtsp = batch
    ? batch.channels.some(channel => isHuaweiRtspSource(channel.url))
    : selectedChannel != null && isHuaweiRtspSource(selectedChannel.url)
  const rtspOptions = copying
    ? getTaskCopyRtspOptions(initialValues, selectedChannel, appConfig, copyRtspOverrides)
    : { preferRtspLiveRecording: preferRtspLive, allowRtspPlaybackExtension: allowRtspExtension }
  const canRecordNow = (channel: ChannelConfig) => {
    if (getRecordingSourceMode(channel.url) === 'live') return true
    if (!isRtspSource(channel.url) || /[?&](?:playseek|starttime|endtime)=/i.test(channel.url)) return false
    return isHuaweiRtspSource(channel.url)
      ? rtspOptions.preferRtspLiveRecording === true
      : appConfig?.preferRtspLiveRecording === true
  }
  const showQuickActions = entry === 'channel' && !lookbackOnly &&
    (batch ? batch.channels.every(canRecordNow) : selectedChannel && canRecordNow(selectedChannel))
  const submitting = form.formState.isSubmitting

  // 仅在弹窗从关闭到打开的那次渲染重置表单。打开期间 initialValues/channels 等引用
  // 可能变化（如 EPG 节目切换、后台刷新），不应覆盖用户正在编辑的内容。
  const wasOpenRef = useRef(false)

  useEffect(() => {
    if (!open) {
      wasOpenRef.current = false
      return
    }
    if (wasOpenRef.current) {
      return
    }
    wasOpenRef.current = true
    if (!copying) {
      optionsInitialized.current = appConfig != null
      // 与表单 reset 同步，在每次打开时读取当时的全局默认值。
      // eslint-disable-next-line react-hooks/set-state-in-effect
      setPreferRtspLive(initialValues?.preferRtspLiveRecording ?? appConfig?.preferRtspLiveRecording ?? false)
      setAllowRtspExtension(initialValues?.allowRtspPlaybackExtension ?? appConfig?.allowRtspPlaybackExtension ?? false)
    }

    if (initialValues || copying) {
      const initialCopyChannel = copying
        ? resolveTaskCopyChannel(selectableChannels, initialValues?.channelId, initialValues?.channelSourceKey)
        : undefined
      const start = initialValues?.startTime ?? new Date()
      const end = initialValues?.endTime ?? new Date(start.getTime() + 30 * 60 * 1000)
      const startWithPadding = fromEpg
        ? new Date(start.getTime() - EPG_DEFAULT_PADDING_MINUTES * 60 * 1000)
        : start
      const endWithPadding = fromEpg
        ? new Date(end.getTime() + EPG_DEFAULT_PADDING_MINUTES * 60 * 1000)
        : end
      form.reset({
        channelId: copying
          ? String(initialCopyChannel?.id ?? '')
          : initialValues?.channelId != null &&
            (!lookbackOnly || selectableChannels.some((channel) => channel.id === initialValues.channelId))
            ? String(initialValues.channelId)
            : lookbackOnly || fromEpg
              ? ''
              : String(channels[0]?.id ?? ''),
        expectedChannelSourceKey: initialCopyChannel?.sourceKey,
        startTime: startWithPadding,
        endTime: endWithPadding,
        defaultStartIsNow: !copying && !fromEpg && initialValues?.startTime == null,
        startTimeManual: false,
        endTimeManual: false,
        prePaddingMinutes: EPG_DEFAULT_PADDING_MINUTES,
        postPaddingMinutes: EPG_DEFAULT_PADDING_MINUTES,
        taskName: initialValues?.taskName ?? '',
      })
      return
    }

    let draft: { channelId?: number; startTime?: string; endTime?: string; taskName?: string } | null = null
    try {
      const stored = window.localStorage.getItem('rtsp_task_draft')
      if (stored) draft = JSON.parse(stored)
    } catch {
      // 浏览器禁用存储或旧草稿损坏时，继续使用新任务默认值。
    }
    const defaultStart = new Date()
    const defaultEnd = new Date(defaultStart.getTime() + 30 * 60 * 1000)
    let startTime = defaultStart
    let endTime = defaultEnd
    if (draft?.startTime) {
      const d = new Date(draft.startTime)
      if (!isNaN(d.getTime())) startTime = d
    }
    if (draft?.endTime) {
      const d = new Date(draft.endTime)
      if (!isNaN(d.getTime()) && d > startTime) endTime = d
    }
    const preferredChannelId = lookbackOnly
      ? ''
      : draft?.channelId && channels.some((channel) => channel.id === draft.channelId)
        ? String(draft.channelId)
        : String(channels[0]?.id ?? '')
    form.reset({
      channelId: preferredChannelId,
      startTime,
      endTime,
      defaultStartIsNow: !draft?.startTime,
      startTimeManual: false,
      endTimeManual: false,
      prePaddingMinutes: EPG_DEFAULT_PADDING_MINUTES,
      postPaddingMinutes: EPG_DEFAULT_PADDING_MINUTES,
      taskName: draft?.taskName ?? '',
    })
  }, [open, initialValues, channels, selectableChannels, copying, fromEpg, lookbackOnly, form, appConfig])

  useEffect(() => {
    if (open && !copying && appConfig && !optionsInitialized.current) {
      optionsInitialized.current = true
      // 首次异步载入配置时初始化尚未可编辑的选项。
      // eslint-disable-next-line react-hooks/set-state-in-effect
      setPreferRtspLive(initialValues?.preferRtspLiveRecording ?? appConfig.preferRtspLiveRecording)
      setAllowRtspExtension(initialValues?.allowRtspPlaybackExtension ?? appConfig.allowRtspPlaybackExtension)
    }
  }, [open, copying, appConfig, initialValues])

  const updateEpgPadding = (nextPre: number, nextPost: number) => {
    if (!fromEpg) {
      return
    }

    const start = form.getValues('startTime')
    const end = form.getValues('endTime')
    const preDelta = nextPre - prePaddingMinutes
    const postDelta = nextPost - postPaddingMinutes
    form.setValue('prePaddingMinutes', nextPre, { shouldDirty: true })
    form.setValue('postPaddingMinutes', nextPost, { shouldDirty: true })
    if (start && !form.getValues('startTimeManual')) {
      form.setValue('startTime', new Date(start.getTime() - preDelta * 60 * 1000), {
        shouldDirty: true,
        shouldValidate: true,
      })
    }
    if (end && !form.getValues('endTimeManual')) {
      form.setValue('endTime', new Date(end.getTime() + postDelta * 60 * 1000), {
        shouldDirty: true,
        shouldValidate: true,
      })
    }
  }

  const onPaddingInput = (part: 'pre' | 'post', raw: string) => {
    const parsed = Number(raw)
    if (!Number.isFinite(parsed)) {
      return
    }
    const value = Math.max(0, Math.round(parsed))
    updateEpgPadding(
      part === 'pre' ? value : prePaddingMinutes,
      part === 'post' ? value : postPaddingMinutes,
    )
  }

  const buildPayload = (
    values: TaskFormValues,
    channel: ChannelConfig | undefined,
    recordImmediately = false,
  ): CreateTaskPayload => ({
    channelId: parseInt(values.channelId),
    startTime: serializeTaskFormTime(values.startTime, copying ? initialValues?.originalStartTime : undefined),
    endTime: serializeTaskFormTime(values.endTime, copying ? initialValues?.originalEndTime : undefined),
    taskName: values.taskName?.trim() || null,
    ...(lookbackOnly ? { isLookback: true } : {}),
    ...(!lookbackOnly && (recordImmediately || (values.defaultStartIsNow && !values.startTimeManual))
      ? { startImmediately: true } : {}),
    ...(copying
      ? {
          expectedChannelSourceKey: values.expectedChannelSourceKey,
          ...getTaskCopyRtspOptions(initialValues, channel, appConfig, copyRtspOverrides),
        }
      : channel && isHuaweiRtspSource(channel.url) && appConfig ? rtspOptions : {}),
  })

  const buildBatch = (targets: ChannelConfig[], values: TaskFormValues, recordImmediately = false) =>
    targets.map(channel => ({
      ...buildPayload(values, channel, recordImmediately),
      channelId: channel.id,
      expectedChannelSourceKey: channel.sourceKey,
      keepEndTime: values.endTimeManual && !recordImmediately,
    }))

  const onSubmit = async (values: TaskFormValues, recordImmediately = false) => {
    if (batch) {
      const liveOnly = batch.channels.some(channel => isDefinitelyLiveOnlySource(channel.url))
      if (liveOnly && values.endTime <= getNow()) {
        form.setError('endTime', { message: '所选频道包含直播源，结束时间必须晚于当前时间' })
        return
      }
      await batch.submit(buildBatch(batch.channels, values, recordImmediately))
      return
    }
    const channel = copying
      ? resolveTaskCopyChannel(selectableChannels, values.channelId, values.expectedChannelSourceKey)
      : selectableChannels.find((item) => String(item.id) === values.channelId)
    if (copying && !channel) {
      form.setError('channelId', { message: '请重新选择频道并确认录制源' })
      return
    }
    if ((lookbackOnly || fromEpg) && !channel) {
      form.setError('channelId', {
        message: lookbackOnly ? '所选频道不可用于回看，请重新选择频道' : '所选频道已不可用，请重新选择频道',
      })
      return
    }
    const payload = buildPayload(values, channel, recordImmediately)
    if (copying && compareTaskTimes(payload.endTime, payload.startTime) <= 0) {
      form.setError('endTime', { message: '结束时间必须大于开始时间' })
      return
    }
    if (!fromEpg && !lookbackOnly && channel && getRecordingSourceMode(channel.url) === 'live' && !isHlsSource(channel.url)) {
      const now = getNow()
      const pastEnd = copying ? compareTaskTimes(payload.endTime, now.toISOString()) <= 0 : values.endTime <= now
      if (pastEnd) {
        form.setError('endTime', { message: '直播录制的结束时间必须晚于当前时间' })
        return
      }
    }
    const created = await createTask(payload)
    if (created && !initialValues && !copying) {
      try {
        window.localStorage.setItem('rtsp_task_draft', JSON.stringify(payload))
      } catch {
        // 保存草稿失败不影响已创建的任务。
      }
    }
    if (created || fromEpg) {
      onOpenChange(false)
    }
  }

  const recordNow = (minutes: number) => {
    const now = getNow()
    form.setValue('startTime', now, { shouldDirty: true })
    form.setValue('endTime', new Date(now.getTime() + minutes * 60 * 1000), { shouldDirty: true })
    void form.handleSubmit((values) => onSubmit(values, true))()
  }

  return (
    <Dialog open={open} onOpenChange={(next) => { if (!submitting || fromEpg) onOpenChange(next) }}>
      <DialogContent
        className="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-x-hidden overflow-y-auto sm:max-w-[500px]"
      >
        <DialogHeader>
          <DialogTitle>
            {batch ? '批量添加任务' : entry === 'task'
              ? '使用相同参数新建任务'
              : lookbackOnly
                ? '回看录制'
                : fromEpg
                  ? '预约录制'
                  : entry === 'retry'
                    ? '重新安排直播录制'
                    : '新建录制任务'}
          </DialogTitle>
          <DialogDescription>
            {batch ? `${batch.channels.length} 个频道共用同一时段（本地时间）` : entry === 'task'
              ? '已根据历史任务预填参数。同频道同起止时间仍会判为重复，请修改日期/时间后提交。时间为本地时区。'
              : lookbackOnly
                ? '已排除明确仅支持直播的 UDP、RTP 及其 HTTP 转发源；未匹配时请手动选择。所选源仍需支持回看，否则可能录制失败或录到当前直播。时间为本地时区。'
                : fromEpg
                  ? '已按节目表预填时间，默认前后各留 20 分钟；可调整冗余时长或手动修改起止时间。时间为本地时区。'
                  : entry === 'retry'
                    ? '原直播时段已结束，请选择新的录制时间。原任务记录会保留。'
                    : '请设置录制频道和时间段。时间为本地时区。'}
          </DialogDescription>
        </DialogHeader>
        <Form {...form}>
          <form onSubmit={(event) => void form.handleSubmit((values) => onSubmit(values))(event)} className="space-y-4">
            <FormField
              control={form.control}
              name="channelId"
              render={() => {
                if (batch) {
                  return (
                    <ul className="max-h-36 divide-y overflow-y-auto rounded-md border px-3 text-sm" aria-label="录制频道">
                      {batch.channels.map(channel => (
                        <li key={channel.id} className="py-2">
                          <div className="flex items-center justify-between gap-2">
                            <span className="min-w-0 break-all">{channel.name}</span>
                            <ChannelProtocolBadge url={channel.url} className="shrink-0" />
                          </div>
                          {batch.errors.has(channel.id) && (
                            <p className="mt-1 text-xs text-destructive">{batch.errors.get(channel.id)}</p>
                          )}
                        </li>
                      ))}
                    </ul>
                  )
                }
                const selectedLines = selectedChannel
                  ? formatChannelCodecSummaryLines(channelProfiles[selectedChannel.id])
                  : null
                const sourceLabel = fromEpg && selectedChannel
                  ? `#${selectedChannel.id} · ${selectedChannel.group?.trim() || '未分组'}`
                  : null
                return (
                  <FormItem className="flex flex-col">
                    <FormLabel>频道</FormLabel>
                    <Popover modal open={openCombobox} onOpenChange={setOpenCombobox}>
                      <PopoverTrigger asChild>
                        <FormControl>
                          <Button
                            variant="outline"
                            role="combobox"
                            className={cn('h-auto min-h-10 w-full min-w-0 justify-between gap-2 overflow-hidden p-0', !selectedChannel && 'text-muted-foreground')}
                          >
                            {selectedChannel ? (
                              <span className="flex min-w-0 flex-1 items-stretch gap-2.5 text-left">
                                <span className="flex w-20 shrink-0 items-center justify-center self-stretch bg-muted/40">
                                  <ChannelLogo
                                    name={selectedChannel.name}
                                    className="h-9 w-14"
                                    fallbackClassName="rounded-none text-xs"
                                  />
                                </span>
                                <span className="flex min-w-0 flex-1 flex-col justify-center gap-0.5 py-2">
                                  <span className="flex min-w-0 items-center gap-2">
                                    <span className="truncate">{selectedChannel.name}</span>
                                    <ChannelProtocolBadge url={selectedChannel.url} className="shrink-0" />
                                  </span>
                                  {(sourceLabel || selectedLines) && (
                                    <>
                                      {(sourceLabel || selectedLines?.codec) && (
                                        <span className="w-full max-w-full break-words text-left text-[11px] font-normal leading-tight text-muted-foreground">
                                          {[sourceLabel, selectedLines?.codec].filter(Boolean).join(' · ')}
                                        </span>
                                      )}
                                      {selectedLines?.details && (
                                        <span className="w-full max-w-full break-words text-left text-[11px] font-normal leading-tight text-muted-foreground">
                                          {selectedLines.details}
                                        </span>
                                      )}
                                    </>
                                  )}
                                </span>
                              </span>
                            ) : (
                              <span className="truncate px-3 py-2 text-left">选择频道...</span>
                            )}
                            <ChevronsUpDown className="mr-3 h-4 w-4 shrink-0 opacity-50" />
                          </Button>
                        </FormControl>
                      </PopoverTrigger>
                      <PopoverContent
                        className="flex max-h-[var(--radix-popover-content-available-height)] w-[var(--radix-popover-trigger-width)] flex-col overflow-hidden p-0"
                        align="start"
                        sideOffset={4}
                        collisionPadding={16}
                        onOpenAutoFocus={(event) => {
                          // 触屏设备不自动聚焦搜索框，避免每次打开都弹出软键盘
                          if (window.matchMedia('(pointer: coarse)').matches) {
                            event.preventDefault()
                          }
                        }}
                      >
                        <Command className="min-h-0 [&_[cmdk-input-wrapper]]:shrink-0">
                          <CommandInput placeholder="搜索频道..." />
                          <CommandList className="min-h-0 max-h-[min(55dvh,420px)] overscroll-contain">
                            <CommandEmpty>未找到频道</CommandEmpty>
                            {channelGroups.map(({ group, items }) => (
                              <CommandGroup key={group ?? ''} heading={group ?? '匹配频道'}>
                                {items.map((channel) => {
                                  const sourceGroup = group ?? (channel.group?.trim() || '未分组')
                                  const summary = formatChannelCodecSummaryLines(channelProfiles[channel.id])
                                  const codec = summary ? [summary.codec, summary.details].filter(Boolean).join(' · ') : ''
                                  return (
                                    <CommandItem
                                      value={`${channel.id} ${channel.name} ${sourceGroup} ${codec}`}
                                      key={channel.id}
                                      className="gap-2 py-0.5"
                                      onSelect={() => {
                                        setOpenCombobox(false)
                                        if (copying) {
                                          if (!hasChannelSourceKey(channel.sourceKey)) {
                                            form.setError('channelId', { message: '无法核验所选频道的录制源，请刷新或更新服务后重试' })
                                            return
                                          }
                                          if (channel.id !== selectedChannel?.id || channel.sourceKey !== expectedChannelSourceKey) {
                                            setCopyRtspOverrides({})
                                          }
                                          form.setValue('expectedChannelSourceKey', channel.sourceKey)
                                        }
                                        form.setValue('channelId', String(channel.id), { shouldValidate: copying || lookbackOnly })
                                      }}
                                    >
                                      <Check
                                        className={cn(
                                          'mr-2 h-4 w-4 shrink-0',
                                          channel.id === selectedChannel?.id ? 'opacity-100' : 'opacity-0',
                                        )}
                                      />
                                      <ChannelLogo name={channel.name} className="h-6 w-10 shrink-0" />
                                      <div className="flex min-w-0 flex-1 flex-col">
                                        <div className="flex min-w-0 items-center gap-1.5">
                                          <span className="truncate text-sm leading-4">
                                            {channel.id} - {channel.name}
                                          </span>
                                          <ChannelProtocolBadge url={channel.url} className="shrink-0" />
                                        </div>
                                        <span
                                          className="truncate text-[10px] leading-[14px] text-muted-foreground"
                                          title={summary?.codec}
                                        >
                                          {group === null && `${sourceGroup} · `}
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
                    {copyChannelWarning && <FormDescription>{copyChannelWarning}</FormDescription>}
                    {fromEpg && !selectedChannel && <FormDescription>未自动选中录制频道，请手动选择。</FormDescription>}
                    <FormMessage />
                  </FormItem>
                )
              }}
            />
            {huaweiRtsp && (
              <div className="space-y-3 rounded-md border p-3">
                <div className="flex items-center justify-between gap-3">
                  <div>
                    <label htmlFor="task-rtsp-live" className="text-sm font-medium">优先直接录制 RTSP 直播</label>
                    <p className="text-xs text-muted-foreground">过去的开始时间仍使用回放；{batch ? '仅影响所选华为 RTSP 频道。' : '仅影响当前任务。'}</p>
                  </div>
                  <Switch
                    id="task-rtsp-live"
                    checked={rtspOptions.preferRtspLiveRecording === true}
                    disabled={copying ? rtspOptions.preferRtspLiveRecording === undefined : !appConfig}
                    onCheckedChange={copying
                      ? (checked) => setCopyRtspOverrides((current) => ({ ...current, preferRtspLiveRecording: checked }))
                      : setPreferRtspLive}
                  />
                </div>
                <div className="flex items-center justify-between gap-3">
                  <div>
                    <label htmlFor="task-rtsp-extension" className="text-sm font-medium">允许延长录制中的 RTSP 回放</label>
                    <p className="text-xs text-muted-foreground">开启会使用 2099 年结束时间；关闭后只能缩短。</p>
                  </div>
                  <Switch
                    id="task-rtsp-extension"
                    checked={rtspOptions.allowRtspPlaybackExtension === true}
                    disabled={copying ? rtspOptions.allowRtspPlaybackExtension === undefined : !appConfig}
                    onCheckedChange={copying
                      ? (checked) => setCopyRtspOverrides((current) => ({ ...current, allowRtspPlaybackExtension: checked }))
                      : setAllowRtspExtension}
                  />
                </div>
              </div>
            )}
            {fromEpg && (
              <div className="grid grid-cols-2 gap-3 rounded-md border bg-muted/20 p-3">
                <div className="space-y-1.5">
                  <label htmlFor="epg-pre-padding" className="text-xs font-medium text-muted-foreground">
                    前冗余（分钟）
                  </label>
                  <Input
                    id="epg-pre-padding"
                    type="number"
                    min={0}
                    step={1}
                    inputMode="numeric"
                    value={startTimeManual ? '' : prePaddingMinutes}
                    placeholder={startTimeManual ? '已手动' : undefined}
                    disabled={startTimeManual}
                    title={startTimeManual ? '开始时间已手动调整，前冗余不再自动应用' : undefined}
                    onChange={(event) => onPaddingInput('pre', event.target.value)}
                    className="h-9"
                  />
                </div>
                <div className="space-y-1.5">
                  <label htmlFor="epg-post-padding" className="text-xs font-medium text-muted-foreground">
                    后冗余（分钟）
                  </label>
                  <Input
                    id="epg-post-padding"
                    type="number"
                    min={0}
                    step={1}
                    inputMode="numeric"
                    value={endTimeManual ? '' : postPaddingMinutes}
                    placeholder={endTimeManual ? '已手动' : undefined}
                    disabled={endTimeManual}
                    title={endTimeManual ? '结束时间已手动调整，后冗余不再自动应用' : undefined}
                    onChange={(event) => onPaddingInput('post', event.target.value)}
                    className="h-9"
                  />
                </div>
                <p className="col-span-2 text-[11px] text-muted-foreground">
                  默认前后各 {EPG_DEFAULT_PADDING_MINUTES} 分钟；手动修改过的时间不再自动应用冗余。
                </p>
              </div>
            )}
            {showQuickActions && (
              <div className="flex flex-wrap gap-2">
                <Button type="button" variant="outline" size="sm" disabled={submitting} onClick={() => recordNow(30)}>现在录 30 分钟</Button>
                <Button type="button" variant="outline" size="sm" disabled={submitting} onClick={() => recordNow(60)}>现在录 1 小时</Button>
              </div>
            )}
            <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
              <FormField
                control={form.control}
                name="startTime"
                render={({ field }) => (
                  <FormItem className="flex flex-col">
                    <FormLabel>开始时间</FormLabel>
                    <DateTimePicker
                      date={field.value}
                      setDate={(date) => {
                        field.onChange(date)
                        form.setValue('startTimeManual', true, { shouldDirty: true })
                      }}
                    />
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="endTime"
                render={({ field }) => (
                  <FormItem className="flex flex-col">
                    <FormLabel>结束时间</FormLabel>
                    <DateTimePicker
                      date={field.value}
                      setDate={(date) => {
                        field.onChange(date)
                        form.setValue('endTimeManual', true, { shouldDirty: true })
                      }}
                    />
                    <FormMessage />
                  </FormItem>
                )}
              />
            </div>
            <FormField
              control={form.control}
              name="taskName"
              render={({ field }) => (
                <FormItem>
                  <FormLabel>任务名称 (可选)</FormLabel>
                  <FormControl>
                    <Input placeholder={batch ? '留空自动命名' : 'Playback'} {...field} />
                  </FormControl>
                  {!batch && <FormDescription>如果不填写，将自动生成默认名称。</FormDescription>}
                  <FormMessage />
                </FormItem>
              )}
            />
            {open && batch ? (
              <>
                <TaskSpaceEstimate channels={batch.channels} lookback={false} />
                <TaskDraftWarning buildPayload={values => buildBatch(batch.channels, values)} />
              </>
            ) : open && selectedChannel && (
              <>
                <TaskSpaceEstimate channels={[selectedChannel]} lookback={lookbackOnly} />
                <TaskDraftWarning buildPayload={values => buildPayload(values, selectedChannel)} />
              </>
            )}
            <DialogFooter className="gap-2 sm:gap-0">
              <Button type="button" variant="outline" disabled={!fromEpg && submitting} onClick={() => onOpenChange(false)}>
                取消
              </Button>
              <Button type="submit" disabled={!fromEpg && submitting}>
                {!fromEpg && submitting ? '提交中…' : batch ? `创建 ${batch.channels.length} 个任务` : '提交任务'}
              </Button>
            </DialogFooter>
          </form>
        </Form>
      </DialogContent>
    </Dialog>
  )
}