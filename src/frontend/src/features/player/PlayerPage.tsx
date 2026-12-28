import { useEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { Film, MonitorPlay, Search, Tv } from 'lucide-react'

import { Input } from '@/components/ui/input'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/components/ui/select'
import { cn } from '@/lib/utils'
import { useAppContext } from '../../app/context'
import type { ChannelConfig, RecordingFileInfo } from '../../types'
import { useEpgContext } from '../epg/context/useEpgContext'
import type { CurrentProgramInfo, EpgProgram } from '../epg/types/epg'
import ChannelLogo from '../shared/ChannelLogo'
import { formatBytes, formatDuration } from '../shared/format'
import { formatChannelCodecSummaryLines } from '../shared/channel-probe'
import ChannelPlayer from './ChannelPlayer'
import { canPlayChannel, findCurrentProgram } from './lib.ts'

const ALL_GROUPS = '__all__'
const UNGROUPED = '__ungrouped__'

type SourceMode = 'channels' | 'recordings'

const channelGroupKey = (channel: ChannelConfig) => channel.group?.trim() || ''

const sortGroups = <T,>(entries: [string, T][]) =>
  entries.sort(([left], [right]) => {
    if (!left) return 1
    if (!right) return -1
    return left.localeCompare(right, 'zh-CN')
  })

const getRecordingPlayPath = (fileName: string) =>
  `/api/recordings/play/${encodeURIComponent(fileName)}`

const isPlayableRecording = (record: RecordingFileInfo) =>
  record.fileSizeBytes > 0 && record.fileName.toLowerCase().endsWith('.ts')

export default function PlayerPage() {
  const { channels, channelProfiles, recordings, recordingsStatus, appConfig } = useAppContext()
  const { currentPrograms, getChannelPrograms } = useEpgContext()
  const [searchParams, setSearchParams] = useSearchParams()
  const [mode, setMode] = useState<SourceMode>(() =>
    searchParams.has('recording') ? 'recordings' : 'channels')
  const [query, setQuery] = useState('')
  const [groupFilter, setGroupFilter] = useState(ALL_GROUPS)
  const [playbackStarted, setPlaybackStarted] = useState(false)
  const [nextProgramState, setNextProgramState] = useState<{ key: string; program: EpgProgram | null } | null>(null)
  const selectedItemRef = useRef<HTMLButtonElement | null>(null)

  const playableChannels = useMemo(() => channels.filter(canPlayChannel), [channels])
  const playableRecordings = useMemo(
    () => recordings
      .filter(isPlayableRecording)
      .sort((left, right) => new Date(right.recordedAt).getTime() - new Date(left.recordedAt).getTime()),
    [recordings],
  )

  const channelParam = searchParams.get('channel')
  const recordingParam = searchParams.get('recording')
  const linkedChannelId = channelParam !== null && /^\d+$/.test(channelParam) ? Number(channelParam) : null
  const selectedChannel =
    playableChannels.find((channel) => channel.id === linkedChannelId) ?? playableChannels[0]
  const selectedRecording =
    playableRecordings.find((record) => record.fileName === recordingParam) ?? playableRecordings[0]

  const currentProgramByChannel = useMemo(() => {
    const map = new Map<number, CurrentProgramInfo>()
    if (currentPrograms.length === 0) {
      return map
    }
    for (const channel of playableChannels) {
      const program = findCurrentProgram(channel.name, currentPrograms)
      if (program) {
        map.set(channel.id, program)
      }
    }
    return map
  }, [currentPrograms, playableChannels])

  const selectedCurrentProgram = mode === 'channels' && selectedChannel
    ? currentProgramByChannel.get(selectedChannel.id) ?? null
    : null
  const selectedCurrentChannelId = selectedCurrentProgram?.channelId ?? null
  const selectedCurrentProgramId = selectedCurrentProgram?.program.id ?? null
  const selectedCurrentEndTime = selectedCurrentProgram?.endTime.getTime() ?? 0
  const nextProgramKey = selectedCurrentProgram
    ? `${selectedCurrentProgram.channelId}:${selectedCurrentProgram.program.id}:${selectedCurrentEndTime}`
    : null
  const selectedNextProgram = nextProgramState?.key === nextProgramKey ? nextProgramState.program : null

  useEffect(() => {
    if (!nextProgramKey || !selectedCurrentChannelId) {
      return
    }
    let active = true
    void getChannelPrograms(selectedCurrentChannelId)
      .then((programs) => {
        if (!active) {
          return
        }
        const next = programs
          .filter((item) =>
            item.id !== selectedCurrentProgramId &&
            item.startTime.getTime() >= selectedCurrentEndTime - 1000)
          .sort((left, right) => left.startTime.getTime() - right.startTime.getTime())[0] ?? null
        setNextProgramState({ key: nextProgramKey, program: next })
      })
      .catch(() => {
        if (active) {
          setNextProgramState({ key: nextProgramKey, program: null })
        }
      })
    return () => {
      active = false
    }
  }, [
    getChannelPrograms,
    nextProgramKey,
    selectedCurrentChannelId,
    selectedCurrentEndTime,
    selectedCurrentProgramId,
  ])

  const groups = useMemo(() => {
    const counts = new Map<string, number>()
    for (const channel of playableChannels) {
      const key = channelGroupKey(channel)
      counts.set(key, (counts.get(key) ?? 0) + 1)
    }
    return sortGroups([...counts.entries()]).map(([key, count]) => ({
      key: key || UNGROUPED,
      label: key || '未分组',
      count,
    }))
  }, [playableChannels])

  const filteredChannels = useMemo(() => {
    const keyword = query.trim().toLowerCase()
    return playableChannels.filter((channel) => {
      const group = channelGroupKey(channel)
      if (groupFilter === UNGROUPED) {
        if (group) return false
      } else if (groupFilter !== ALL_GROUPS && group !== groupFilter) {
        return false
      }
      if (!keyword) {
        return true
      }
      const programTitle = currentProgramByChannel.get(channel.id)?.program.title.toLowerCase() ?? ''
      return channel.name.toLowerCase().includes(keyword) || programTitle.includes(keyword)
    })
  }, [currentProgramByChannel, groupFilter, playableChannels, query])

  const groupedChannels = useMemo(() => {
    const grouped = new Map<string, ChannelConfig[]>()
    for (const channel of filteredChannels) {
      const key = channelGroupKey(channel)
      const list = grouped.get(key)
      if (list) {
        list.push(channel)
      } else {
        grouped.set(key, [channel])
      }
    }
    return sortGroups([...grouped.entries()]).map(([key, items]) => ({
      key,
      label: key || '未分组',
      items,
    }))
  }, [filteredChannels])

  const filteredRecordings = useMemo(() => {
    const keyword = query.trim().toLowerCase()
    return playableRecordings.filter((record) =>
      !keyword || record.fileName.toLowerCase().includes(keyword))
  }, [playableRecordings, query])

  useEffect(() => {
    if (mode !== 'channels' || !selectedChannel || channelParam === String(selectedChannel.id)) {
      return
    }
    const next = new URLSearchParams(searchParams)
    next.delete('recording')
    next.set('channel', String(selectedChannel.id))
    setSearchParams(next, { replace: true })
  }, [channelParam, mode, searchParams, selectedChannel, setSearchParams])

  useEffect(() => {
    if (mode !== 'recordings' || !selectedRecording || recordingParam === selectedRecording.fileName) {
      return
    }
    const next = new URLSearchParams(searchParams)
    next.delete('channel')
    next.set('recording', selectedRecording.fileName)
    setSearchParams(next, { replace: true })
  }, [mode, recordingParam, searchParams, selectedRecording, setSearchParams])

  useEffect(() => {
    selectedItemRef.current?.scrollIntoView({ block: 'nearest' })
  }, [mode, selectedChannel?.id, selectedRecording?.fileName])

  const switchMode = (nextMode: SourceMode) => {
    if (nextMode === mode) {
      return
    }
    setPlaybackStarted(false)
    setMode(nextMode)
    setQuery('')
    const next = new URLSearchParams(searchParams)
    if (nextMode === 'recordings') {
      next.delete('channel')
      if (selectedRecording) {
        next.set('recording', selectedRecording.fileName)
      } else {
        next.delete('recording')
      }
    } else {
      next.delete('recording')
      if (selectedChannel) {
        next.set('channel', String(selectedChannel.id))
      } else {
        next.delete('channel')
      }
    }
    setSearchParams(next, { replace: true })
  }

  const selectChannel = (channel: ChannelConfig) => {
    setMode('channels')
    setPlaybackStarted(true)
    if (channel.id === selectedChannel?.id && mode === 'channels') {
      return
    }
    const next = new URLSearchParams(searchParams)
    next.delete('recording')
    next.set('channel', String(channel.id))
    setSearchParams(next, { replace: true })
  }

  const selectRecording = (record: RecordingFileInfo) => {
    setMode('recordings')
    setPlaybackStarted(true)
    if (record.fileName === recordingParam && mode === 'recordings') {
      return
    }
    const next = new URLSearchParams(searchParams)
    next.delete('channel')
    next.set('recording', record.fileName)
    setSearchParams(next, { replace: true })
  }

  const recordingPlayPath = selectedRecording ? getRecordingPlayPath(selectedRecording.fileName) : ''

  return (
    <div className="flex h-[calc(100dvh-5.5rem)] min-h-[24rem] flex-col gap-3 lg:h-[calc(100dvh-6.5rem)] lg:flex-row">
      <aside className="flex h-64 min-h-0 shrink-0 flex-col overflow-hidden rounded-xl border border-border/70 bg-card lg:h-auto lg:w-72 xl:w-80">
        <div className="shrink-0 space-y-2 border-b p-3">
          <div className="grid grid-cols-2 gap-1 rounded-lg bg-muted p-1 text-xs">
            <button
              type="button"
              onClick={() => switchMode('channels')}
              aria-pressed={mode === 'channels'}
              className={cn(
                'inline-flex items-center justify-center gap-1.5 rounded-md px-2 py-1.5 font-medium transition-colors',
                mode === 'channels'
                  ? 'bg-background text-foreground shadow-sm'
                  : 'text-muted-foreground hover:text-foreground',
              )}
            >
              <Tv className="h-3.5 w-3.5" />
              频道
            </button>
            <button
              type="button"
              onClick={() => switchMode('recordings')}
              aria-pressed={mode === 'recordings'}
              className={cn(
                'inline-flex items-center justify-center gap-1.5 rounded-md px-2 py-1.5 font-medium transition-colors',
                mode === 'recordings'
                  ? 'bg-background text-foreground shadow-sm'
                  : 'text-muted-foreground hover:text-foreground',
              )}
            >
              <Film className="h-3.5 w-3.5" />
              录像
            </button>
          </div>

          <div className="flex items-center justify-between gap-2">
            <div className="flex items-center gap-1.5 text-xs font-medium text-muted-foreground">
              {mode === 'channels' ? <MonitorPlay className="h-3.5 w-3.5" /> : <Film className="h-3.5 w-3.5" />}
              {mode === 'channels' ? '频道列表' : '录像列表'}
              <span className="text-[11px] tabular-nums">
                {mode === 'channels'
                  ? `(${filteredChannels.length}/${playableChannels.length})`
                  : `(${filteredRecordings.length}/${playableRecordings.length})`}
              </span>
            </div>
            {mode === 'channels' && groups.length > 1 && (
              <Select value={groupFilter} onValueChange={setGroupFilter}>
                <SelectTrigger className="h-7 w-28 px-2 text-xs" aria-label="按分组筛选">
                  <SelectValue placeholder="全部分组" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={ALL_GROUPS}>全部分组</SelectItem>
                  {groups.map((group) => (
                    <SelectItem key={group.key} value={group.key}>
                      {group.label} ({group.count})
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            )}
          </div>

          <div className="relative">
            <Search className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted-foreground" />
            <Input
              value={query}
              onChange={(event) => setQuery(event.target.value)}
              placeholder={mode === 'channels' ? '搜索频道或节目' : '搜索录像'}
              className="h-8 pl-8 text-xs"
              aria-label={mode === 'channels' ? '搜索频道或节目' : '搜索录像'}
            />
          </div>
        </div>

        <div className="min-h-0 flex-1 overflow-y-auto px-1.5 py-1.5">
          {mode === 'recordings' ? (
            filteredRecordings.length === 0 ? (
              <div className="flex h-full flex-col items-center justify-center gap-2 px-4 py-6 text-center text-xs text-muted-foreground">
                {playableRecordings.length === 0 ? <Film className="h-4 w-4 opacity-60" /> : <Search className="h-4 w-4 opacity-60" />}
                {playableRecordings.length === 0
                  ? recordingsStatus === 'loading'
                    ? '正在加载录像…'
                    : recordingsStatus === 'error'
                      ? '录像列表加载失败'
                      : '暂无可播放的录像'
                  : '没有匹配的录像'}
              </div>
            ) : (
              <div className="space-y-0.5">
                {filteredRecordings.map((record) => {
                  const active = record.fileName === selectedRecording?.fileName
                  return (
                    <button
                      key={record.fileName}
                      ref={active ? selectedItemRef : undefined}
                      type="button"
                      aria-current={active ? 'true' : undefined}
                      onClick={() => selectRecording(record)}
                      title={record.fileName}
                      className={cn(
                        'flex w-full items-center gap-2 rounded-md px-2 py-1 text-left transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
                        active
                          ? 'bg-primary/10 text-foreground ring-1 ring-inset ring-primary/20'
                          : 'hover:bg-accent/70',
                      )}
                    >
                      <span className="inline-flex h-8 w-10 shrink-0 items-center justify-center rounded-md border border-border/70 bg-muted/50 text-muted-foreground">
                        <Film className="h-4 w-4" />
                      </span>
                      <span className="min-w-0 flex-1">
                        <span className="flex items-center gap-1.5">
                          <span className="truncate text-sm font-medium leading-4">{record.fileName}</span>
                          {active && playbackStarted && (
                            <span className="h-1.5 w-1.5 shrink-0 animate-pulse rounded-full bg-emerald-500" />
                          )}
                        </span>
                        <span className="block truncate text-[10px] leading-[14px] text-muted-foreground">
                          {formatBytes(record.fileSizeBytes)}
                          {' · '}
                          {record.recordedDurationSeconds != null && record.recordedDurationSeconds > 0
                            ? formatDuration(record.recordedDurationSeconds * 1000)
                            : '时长未知'}
                        </span>
                      </span>
                    </button>
                  )
                })}
              </div>
            )
          ) : groupedChannels.length === 0 ? (
            <div className="flex h-full flex-col items-center justify-center gap-2 px-4 py-6 text-center text-xs text-muted-foreground">
              <Search className="h-4 w-4 opacity-60" />
              {playableChannels.length === 0 ? '暂无可播放的频道' : '没有匹配的频道'}
            </div>
          ) : (
            groupedChannels.map((group) => (
              <div key={group.key || UNGROUPED} className="mb-1.5 last:mb-0">
                {(groupedChannels.length > 1 || Boolean(group.key)) && (
                  <div className="sticky top-0 z-10 flex items-center justify-between gap-2 rounded-sm bg-card/95 px-2 py-1 text-[10px] font-medium uppercase tracking-wide text-muted-foreground backdrop-blur">
                    <span className="truncate">{group.label}</span>
                    <span className="tabular-nums">{group.items.length}</span>
                  </div>
                )}
                <div className="mt-0.5 space-y-0.5">
                  {group.items.map((channel) => {
                    const active = channel.id === selectedChannel?.id
                    const program = currentProgramByChannel.get(channel.id)
                    const probeLines = formatChannelCodecSummaryLines(channelProfiles[channel.id])
                    return (
                      <button
                        key={channel.id}
                        ref={active ? selectedItemRef : undefined}
                        type="button"
                        aria-current={active ? 'true' : undefined}
                        onClick={() => selectChannel(channel)}
                        title={channel.name}
                        className={cn(
                          'flex w-full items-center gap-2 rounded-md px-2 py-0.5 text-left transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
                          active
                            ? 'bg-primary/10 text-foreground ring-1 ring-inset ring-primary/20'
                            : 'hover:bg-accent/70',
                        )}
                      >
                        <ChannelLogo
                          name={channel.name}
                          className="h-6 w-10 shrink-0"
                          fallbackClassName="text-[10px]"
                        />
                        <span className="min-w-0 flex-1">
                          <span className="flex items-center gap-1.5">
                            <span className="truncate text-sm font-medium leading-4">{channel.name}</span>
                            {active && playbackStarted && (
                              <span className="h-1.5 w-1.5 shrink-0 animate-pulse rounded-full bg-emerald-500" />
                            )}
                          </span>
                          {program ? (
                            <span className="block truncate text-[11px] leading-4 text-foreground/65">
                              {program.program.title}
                            </span>
                          ) : probeLines ? (
                            <>
                              <span
                                className="block truncate text-[10px] leading-[14px] text-muted-foreground"
                                title={probeLines.codec}
                              >
                                {probeLines.codec}
                              </span>
                              {probeLines.details && (
                                <span
                                  className="block truncate text-[10px] leading-[14px] text-muted-foreground"
                                  title={probeLines.details}
                                >
                                  {probeLines.details}
                                </span>
                              )}
                            </>
                          ) : (
                            <span className="block truncate text-[11px] leading-4 text-muted-foreground">
                              暂无节目与检测信息
                            </span>
                          )}
                        </span>
                      </button>
                    )
                  })}
                </div>
              </div>
            ))
          )}
        </div>
      </aside>

      {mode === 'channels' && selectedChannel ? (
        <ChannelPlayer
          key={`${selectedChannel.id}:${playbackStarted ? 'active' : 'idle'}`}
          channel={selectedChannel}
          probe={channelProfiles[selectedChannel.id]}
          program={currentProgramByChannel.get(selectedChannel.id) ?? null}
          nextProgram={selectedNextProgram}
          signingEnabled={appConfig?.useAuth === true}
          autoStart={playbackStarted}
          onStart={() => setPlaybackStarted(true)}
        />
      ) : mode === 'recordings' && selectedRecording ? (
        <ChannelPlayer
          key={`${selectedRecording.fileName}:${playbackStarted ? 'active' : 'idle'}`}
          channel={{
            id: -1,
            name: selectedRecording.fileName,
            url: recordingPlayPath,
            group: '录像',
          }}
          playPath={recordingPlayPath}
          recording={{
            fileName: selectedRecording.fileName,
            fileSizeBytes: selectedRecording.fileSizeBytes,
            durationSeconds: selectedRecording.recordedDurationSeconds,
          }}
          program={null}
          signingEnabled={appConfig?.useAuth === true}
          autoStart={playbackStarted}
          onStart={() => setPlaybackStarted(true)}
        />
      ) : (
        <section className="flex min-h-0 flex-1 items-center justify-center rounded-xl border border-dashed bg-muted/20 p-6">
          <div className="max-w-sm text-center text-sm text-muted-foreground">
            <MonitorPlay className="mx-auto mb-3 h-10 w-10 opacity-50" />
            <p className="font-medium text-foreground/80">
              {mode === 'recordings' ? '暂无可播放的录像' : '暂无可播放的频道'}
            </p>
            <p className="mt-1 text-xs leading-5">
              {mode === 'recordings'
                ? '请先在「录制管理」中生成录像，或等待当前录制任务完成。'
                : '请先在「频道配置」中添加 RTP、UDP、HTTP 或 RTSP 频道。'}
            </p>
          </div>
        </section>
      )}
    </div>
  )
}
