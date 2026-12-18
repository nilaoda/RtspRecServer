import { memo, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useVirtualizer } from '@tanstack/react-virtual'
import { useNavigate } from 'react-router-dom'
import { CalendarX, List, Search } from 'lucide-react'
import { useAppContext } from '../../../app/context'
import { useCoarseNow, useNow } from '../../shared/now-context'
import { getEpgAllPrograms } from '../../../services/api'
import RecordProgramButton from '../components/RecordProgramButton'
import { useEpgContext } from '../context/useEpgContext'
import { isActiveTask, matchRecordingChannel, namesRelated } from '../lib/recording'
import { isDefinitelyLiveOnlySource } from '../../shared/recording-source'
import Loading from '../../shared/Loading'
import type { EpgProgram } from '../types/epg'
import { cn } from '@/lib/utils'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'

const PX_PER_MINUTE = 4.5
const DAY_MINUTES = 24 * 60
const TIMELINE_WIDTH = DAY_MINUTES * PX_PER_MINUTE
const HEADER_HEIGHT = 38
const ROW_HEIGHT = 64

type GridProgram = {
  start: Date
  end: Date
  program: EpgProgram
}

type GridColumn = {
  channelId: string
  channelName: string
  iconUrl?: string
  category?: string
  programs: GridProgram[]
}

type ChannelMatch = {
  channel: { id: number } | null
  lookback: { id: number } | null
}

type CrossMatch = {
  channelId: string
  channelName: string
  day: string
  program: EpgProgram
}

const dayKey = (d: Date) =>
  `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`

const timeText = (d: Date) =>
  `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`

const minutesOfDay = (d: Date) => d.getHours() * 60 + d.getMinutes() + d.getSeconds() / 60

const dayLabel = (day: string) => `${day.slice(5, 7)}月${day.slice(8, 10)}日`

const dayStart = (day: string) => new Date(`${day}T00:00:00`)

const dayEnd = (day: string) => {
  const start = dayStart(day)
  const end = new Date(start)
  end.setDate(end.getDate() + 1)
  return end
}

// 只有“正在播出”的进度条订阅每秒 tick，避免整张时间轴随秒刷新。
const ProgramProgressBar = ({ start, end }: { start: number; end: number }) => {
  const now = useNow().getTime()
  const pct = end > start
    ? Math.min(100, Math.max(0, ((now - start) / (end - start)) * 100))
    : 0
  return (
    <div className="absolute bottom-1 left-2 right-2 h-1 overflow-hidden rounded-full bg-muted">
      <div className="h-full bg-primary" style={{ width: `${pct}%` }} />
    </div>
  )
}

type ProgramBlockProps = {
  p: GridProgram
  left: number
  width: number
  isCurrent: boolean
  isPast: boolean
  searching: boolean
  isMatch: boolean
  reserved: boolean
  channelName: string
  prefillChannelId: number | undefined
}

const ProgramBlock = memo(function ProgramBlock({
  p,
  left,
  width,
  isCurrent,
  isPast,
  searching,
  isMatch,
  reserved,
  channelName,
  prefillChannelId,
}: ProgramBlockProps) {
  const showTime = width >= 66
  return (
    <div
      className={cn(
        'group absolute bottom-1 top-1 overflow-hidden rounded-md border px-1.5 py-1 pr-6 text-left sm:px-2 sm:pr-7',
        searching
          ? isMatch
            ? 'border-amber-500/60 bg-amber-500/10'
            : 'border-transparent opacity-15'
          : isCurrent
            ? 'border-primary/30 bg-primary/5'
            : isPast
              ? 'border-transparent opacity-40'
              : 'border-border/70 bg-muted/25 hover:border-border hover:bg-muted/40',
      )}
      style={{ left, width }}
      title={`${timeText(p.start)} ${p.program.title}`}
    >
      <div className="flex min-w-0 items-baseline gap-1.5">
        {showTime && (
          <span className="flex-none font-mono text-[10px] text-muted-foreground">{timeText(p.start)}</span>
        )}
        <span className={cn('truncate text-[12px]', isCurrent && 'font-semibold text-primary')}>
          {p.program.title}
        </span>
      </div>
      {isCurrent && <ProgramProgressBar start={p.start.getTime()} end={p.end.getTime()} />}
      <div className="absolute right-0.5 top-1/2 -translate-y-1/2 opacity-0 transition-opacity group-hover:opacity-100 max-lg:opacity-100">
        <RecordProgramButton
          program={p.program}
          channelName={channelName}
          compact
          isPast={isPast}
          reserved={reserved}
          prefillChannelId={prefillChannelId}
          className="h-6 w-6 max-lg:h-5 max-lg:w-5"
        />
      </div>
    </div>
  )
})

type ChannelRowProps = {
  col: GridColumn
  channelWidth: number
  displayDay: string
  now: number
  searching: boolean
  query: string
  reservedProgramIds: Set<string>
  matched?: ChannelMatch
  highlighted: boolean
  onNavigate: (channelId: string) => void
}

const ChannelRow = memo(function ChannelRow({
  col,
  channelWidth,
  displayDay,
  now,
  searching,
  query,
  reservedProgramIds,
  matched,
  highlighted,
  onNavigate,
}: ChannelRowProps) {
  const start = dayStart(displayDay)
  const end = dayEnd(displayDay)
  const visiblePrograms = useMemo(
    () => col.programs.filter((p) => p.end > start && p.start < end),
    [col.programs, end, start],
  )

  return (
    <div className={cn('flex h-full border-b border-border/60', highlighted && 'bg-primary/5')}>
      <button
        type="button"
        onClick={() => onNavigate(col.channelId)}
        title="打开频道节目表"
        className={cn(
          'sticky left-0 z-10 flex w-full flex-none items-center gap-1.5 border-r bg-background px-2 text-left hover:bg-muted sm:gap-2 sm:px-3',
          highlighted && 'ring-1 ring-inset ring-primary/50',
        )}
        style={{ width: channelWidth }}
      >
        {col.iconUrl ? (
          <img src={col.iconUrl} alt="" className="h-6 w-6 flex-none rounded-md object-contain sm:h-7 sm:w-7" />
        ) : (
          <span className="flex h-6 w-6 flex-none items-center justify-center rounded-md bg-muted text-xs font-semibold text-muted-foreground sm:h-7 sm:w-7">
            {col.channelName.charAt(0)}
          </span>
        )}
        <span className="min-w-0 flex-1">
          <span className="block truncate text-xs font-semibold sm:text-sm" title={col.channelName}>
            {col.channelName}
          </span>
          <span className="block truncate text-[10px] text-muted-foreground sm:text-[11px]">
            {col.category || (col.programs.length > 0 ? `${col.programs.length} 档` : '未匹配')}
          </span>
        </span>
      </button>

      <div className="relative flex-none" style={{ width: TIMELINE_WIDTH }}>
        {visiblePrograms.map((p) => {
          const visibleStart = Math.max(p.start.getTime(), start.getTime())
          const visibleEnd = Math.min(p.end.getTime(), end.getTime())
          const left = ((visibleStart - start.getTime()) / 60000) * PX_PER_MINUTE
          const width = Math.max(6, ((visibleEnd - visibleStart) / 60000) * PX_PER_MINUTE - 2)
          const isCurrent = !searching && p.start.getTime() <= now && now < p.end.getTime()
          const isPast = p.end.getTime() <= now
          const isMatch = searching && p.program.title.toLowerCase().includes(query)
          const prefillChannelId = (isPast ? matched?.lookback : matched?.channel)?.id
          return (
            <ProgramBlock
              key={p.program.id}
              p={p}
              channelName={col.channelName}
              left={left}
              width={width}
              isCurrent={isCurrent}
              isPast={isPast}
              searching={searching}
              isMatch={isMatch}
              reserved={reservedProgramIds.has(p.program.id)}
              prefillChannelId={prefillChannelId}
            />
          )
        })}
      </div>
    </div>
  )
})

// 当前时间标签跟随秒级 tick 单独刷新，避免整条时间头每秒重渲染。
const CurrentTimeBadge = ({ displayDay }: { displayDay: string }) => {
  const now = useNow()
  if (dayKey(now) !== displayDay) return null
  return (
    <div
      className="pointer-events-none absolute top-0 z-10 -translate-x-full sm:-translate-x-1/2"
      style={{ left: minutesOfDay(now) * PX_PER_MINUTE }}
    >
      <span className="block rounded-b-md bg-red-500 px-1 py-0.5 font-mono text-[10px] leading-none text-white shadow-sm">
        {timeText(now)}
      </span>
    </div>
  )
}

const TimeHeader = ({ channelWidth, displayDay }: { channelWidth: number; displayDay: string }) => (
  <div className="sticky top-0 z-30 flex h-[38px] flex-none border-b-2 border-border bg-background">
    <div
      className="sticky left-0 z-40 flex flex-none items-center border-r bg-background px-2 text-xs font-medium text-muted-foreground sm:px-3"
      style={{ width: channelWidth }}
    >
      频道
    </div>
    <div className="relative flex-none" style={{ width: TIMELINE_WIDTH }}>
      {Array.from({ length: 24 }, (_, hour) => (
        <span
          key={hour}
          className="absolute top-1/2 -translate-y-1/2 font-mono text-[11px] text-muted-foreground"
          style={{ left: hour * 60 * PX_PER_MINUTE + 4 }}
        >
          {String(hour).padStart(2, '0')}:00
        </span>
      ))}
      <CurrentTimeBadge displayDay={displayDay} />
    </div>
  </div>
)

const CurrentTimeLine = ({ displayDay, channelWidth }: { displayDay: string; channelWidth: number }) => {
  const now = useNow()
  if (dayKey(now) !== displayDay) return null
  return (
    <div
      className="pointer-events-none absolute bottom-0 z-[5] w-px bg-red-500/80"
      style={{ left: channelWidth + minutesOfDay(now) * PX_PER_MINUTE, top: HEADER_HEIGHT }}
    />
  )
}

export default function EpgCurrentPage() {
  const { channels, tasks } = useAppContext()
  const { programsRevision } = useEpgContext()
  const now = useCoarseNow(15000).getTime()
  const navigate = useNavigate()
  const [columns, setColumns] = useState<GridColumn[]>([])
  const [loading, setLoading] = useState(true)
  const scrollRef = useRef<HTMLDivElement>(null)
  const indexSearchRef = useRef<HTMLInputElement>(null)
  const initialScrollDone = useRef(false)
  const [atStart, setAtStart] = useState(true)
  const [atEnd, setAtEnd] = useState(false)
  const [indexOpen, setIndexOpen] = useState(false)
  const [indexQuery, setIndexQuery] = useState('')
  const [highlightId, setHighlightId] = useState<string | null>(null)
  const [programQuery, setProgramQuery] = useState('')
  const [viewDate, setViewDate] = useState<string | null>(null)
  const [crossOpen, setCrossOpen] = useState(false)
  const [pendingFocus, setPendingFocus] = useState<{ channelId: string; programId: string } | null>(null)
  const [channelWidth, setChannelWidth] = useState(() =>
    typeof window !== 'undefined' && window.matchMedia('(min-width: 640px)').matches ? 260 : 144,
  )

  useEffect(() => {
    const media = window.matchMedia('(min-width: 640px)')
    const update = () => setChannelWidth(media.matches ? 260 : 144)
    update()
    media.addEventListener('change', update)
    return () => media.removeEventListener('change', update)
  }, [])

  const rowVirtualizer = useVirtualizer({
    count: columns.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => ROW_HEIGHT,
    overscan: 6,
    getItemKey: (index) => columns[index]?.channelId ?? index,
  })

  useEffect(() => {
    const controller = new AbortController()
    const { signal } = controller
    let timer: number | undefined

    const load = async () => {
      let hasPrograms = false
      try {
        const data = await getEpgAllPrograms(signal)
        if (signal.aborted) return

        const mapped = (data ?? []).map((item) => {
          const programs = [...(item.programs ?? [])]
            .sort((a, b) => a.startTime.localeCompare(b.startTime))
            .map<GridProgram>((p) => {
              const start = new Date(p.startTime)
              const end = new Date(p.endTime)
              return {
                start,
                end,
                program: { id: p.id, title: p.title, startTime: start, endTime: end, category: p.category ?? '' },
              }
            })
          return {
            channelId: item.channel.id,
            channelName: item.channel.name,
            iconUrl: item.channel.iconUrl,
            category: item.channel.categories?.[0] ?? '',
            programs,
          }
        })
        setColumns(mapped)
        hasPrograms = mapped.some((column) => column.programs.length > 0)
      } catch {
        // 保留上次显示的数据，等待重试。
      } finally {
        if (!signal.aborted) {
          setLoading(false)
          if (!hasPrograms) timer = window.setTimeout(load, 5000)
        }
      }
    }

    void load()
    return () => {
      controller.abort()
      window.clearTimeout(timer)
    }
  }, [programsRevision])

  // 频道索引搜索：按名称子串过滤（忽略大小写）
  const filteredChannels = useMemo(() => {
    const query = indexQuery.trim().toLowerCase()
    if (!query) return columns
    return columns.filter((col) => col.channelName.toLowerCase().includes(query))
  }, [columns, indexQuery])

  // 节目搜索：今天命中的在网格内高亮，其他日期的进跨天结果列表
  const query = programQuery.trim().toLowerCase()
  const searching = query !== ''
  const today = dayKey(new Date(now))
  const displayDay = viewDate ?? today

  // 预约状态及当前/未来节目使用全频道匹配；回看从非明确仅直播的源中匹配。
  const matchedByChannel = useMemo(() => {
    const map = new Map<string, ChannelMatch>()
    const lookbackChannels = channels.filter((channel) => !isDefinitelyLiveOnlySource(channel.url))
    for (const col of columns) {
      const channel = matchRecordingChannel(col.channelName, channels)
      const lookback = matchRecordingChannel(col.channelName, lookbackChannels)
      if (channel != null || lookback != null) {
        map.set(col.channelId, { channel, lookback })
      }
    }
    return map
  }, [columns, channels])

  // 已有预约中任务的节目集合：tasks 变化时重算，卡片按节目 id 命中。
  const reservedProgramIds = useMemo(() => {
    const ids = new Set<string>()
    const activeTasks = tasks.filter(isActiveTask)
    if (columns.length === 0 || activeTasks.length === 0) return ids
    for (const col of columns) {
      const matched = matchedByChannel.get(col.channelId)?.channel ?? null
      const related = activeTasks.filter(
        t => (matched != null && t.channelId === matched.id) || namesRelated(t.channelName, col.channelName),
      )
      if (related.length === 0) continue
      const spans = related.map(t => ({
        s: new Date(t.startTime).getTime(),
        e: new Date(t.endTime).getTime(),
      }))
      for (const p of col.programs) {
        const start = p.start.getTime()
        const end = p.end.getTime()
        for (const span of spans) {
          const overlap = Math.min(span.e, end) - Math.max(span.s, start)
          if (overlap > 0 && overlap >= (end - start) * 0.5) {
            ids.add(p.program.id)
            break
          }
        }
      }
    }
    return ids
  }, [columns, matchedByChannel, tasks])

  const { todayMatchCount, crossMatches } = useMemo(() => {
    let todayCount = 0
    const cross: CrossMatch[] = []
    if (searching) {
      for (const col of columns) {
        for (const p of col.programs) {
          if (!p.program.title.toLowerCase().includes(query)) continue
          const day = dayKey(p.start)
          if (day === today) todayCount++
          else
            cross.push({
              channelId: col.channelId,
              channelName: col.channelName,
              day,
              program: p.program,
            })
        }
      }
      cross.sort((a, b) => a.day.localeCompare(b.day) || a.program.startTime.getTime() - b.program.startTime.getTime())
    }
    return { todayMatchCount: todayCount, crossMatches: cross }
  }, [columns, searching, query, today])

  // 清空搜索后自动回到今天
  useEffect(() => {
    if (!searching && viewDate) setViewDate(null)
  }, [searching, viewDate])

  // 从跨天视图回到今天时，允许重新定位到当前时刻。
  useEffect(() => {
    if (!viewDate) initialScrollDone.current = false
  }, [viewDate])

  // 数据加载后把时间轴滚到当前时刻前一段。scrollLeft 只按时间轴计算，
  // 不能再加频道栏宽度，否则固定左栏会把这段提前量吃掉。
  useEffect(() => {
    if (initialScrollDone.current || columns.length === 0 || viewDate) return
    const currentMinutes = minutesOfDay(new Date())
    const leadMinutes = channelWidth >= 240 ? 60 : 25
    scrollRef.current?.scrollTo({
      left: Math.max(0, (currentMinutes - leadMinutes) * PX_PER_MINUTE),
    })
    initialScrollDone.current = true
  }, [channelWidth, columns.length, viewDate])

  // 跨天结果点击后：定位频道行，并把时间轴滚到节目开始位置。
  useEffect(() => {
    if (!pendingFocus || !viewDate) return
    const index = columns.findIndex((col) => col.channelId === pendingFocus.channelId)
    if (index < 0) {
      setPendingFocus(null)
      return
    }
    rowVirtualizer.scrollToIndex(index, { align: 'center' })
    const program = columns[index].programs.find((p) => p.program.id === pendingFocus.programId)
    if (program) {
      const start = dayStart(viewDate)
      const visibleStart = Math.max(program.start.getTime(), start.getTime())
      const left = ((visibleStart - start.getTime()) / 60000) * PX_PER_MINUTE
      scrollRef.current?.scrollTo({ left: Math.max(0, left - 120) })
      setHighlightId(pendingFocus.channelId)
      window.setTimeout(() => setHighlightId((value) => (value === pendingFocus.channelId ? null : value)), 2200)
    }
    setPendingFocus(null)
  }, [columns, pendingFocus, rowVirtualizer, viewDate])

  // 左右翻页箭头：滚到头自动隐藏
  const updateArrows = useCallback(() => {
    const el = scrollRef.current
    if (!el) return
    setAtStart(el.scrollLeft <= 2)
    setAtEnd(el.scrollLeft + el.clientWidth >= el.scrollWidth - 2)
  }, [])

  useEffect(() => {
    updateArrows()
    const el = scrollRef.current
    el?.addEventListener('scroll', updateArrows, { passive: true })
    window.addEventListener('resize', updateArrows)
    return () => {
      el?.removeEventListener('scroll', updateArrows)
      window.removeEventListener('resize', updateArrows)
    }
  }, [updateArrows, columns])

  const page = (direction: number) => {
    const el = scrollRef.current
    el?.scrollBy({ left: direction * (el.clientWidth - 120), behavior: 'smooth' })
  }

  const navigateToChannel = useCallback(
    (channelId: string) => navigate(`/epg/channels/${channelId}`),
    [navigate],
  )

  // 频道索引跳转：直接滚动虚拟行到目标频道。
  const jumpToChannel = useCallback((channelId: string) => {
    const index = columns.findIndex((col) => col.channelId === channelId)
    if (index < 0) return
    rowVirtualizer.scrollToIndex(index, { align: 'center' })
    setHighlightId(channelId)
    window.setTimeout(() => setHighlightId((value) => (value === channelId ? null : value)), 2200)
  }, [columns, rowVirtualizer])

  if (loading && columns.length === 0) {
    return <Loading tip="正在加载节目表..." />
  }

  return (
    <div className="flex h-full min-h-0 flex-col">
      <div className="flex flex-none flex-wrap items-center justify-between gap-2 pb-3">
        <h2 className="text-sm font-semibold text-muted-foreground">
          当前播放
          <span className="ml-3 hidden font-normal lg:inline">
            频道按行排列，节目按时间轴铺开；左右滑动查看全天，点击节目预约/回看
          </span>
        </h2>
        <div className="flex min-w-0 flex-wrap items-center gap-2">
          <div className="relative min-w-0 flex-1 sm:flex-none">
            <Search className="pointer-events-none absolute left-2 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted-foreground" />
            <Input
              value={programQuery}
              onChange={(event) => setProgramQuery(event.target.value)}
              placeholder="搜索节目名..."
              className="h-8 w-full pl-7 text-xs sm:w-44"
            />
          </div>
          {searching && (
            <span className="text-xs text-muted-foreground">
              今日命中 {todayMatchCount} 个
              {crossMatches.length > 0 && ` · 其他日期 ${crossMatches.length} 个`}
            </span>
          )}
          {viewDate && (
            <button
              type="button"
              onClick={() => setViewDate(null)}
              className="flex items-center gap-1 rounded-full border border-border px-2 py-0.5 text-xs text-muted-foreground hover:bg-muted/40"
            >
              <CalendarX className="h-3 w-3" />
              正在显示 {dayLabel(viewDate)} · 回到今天
            </button>
          )}
          {searching && crossMatches.length > 0 && (
            <Popover open={crossOpen} onOpenChange={setCrossOpen}>
              <PopoverTrigger asChild>
                <Button variant="outline" size="sm" className="h-8 gap-1.5">
                  跨天结果 {crossMatches.length}
                </Button>
              </PopoverTrigger>
              <PopoverContent align="end" className="max-h-96 w-80 overflow-y-auto p-1">
                {crossMatches.map((m) => (
                  <button
                    key={`${m.channelId}-${m.program.id}`}
                    type="button"
                    onClick={() => {
                      setCrossOpen(false)
                      setViewDate(m.day)
                      setPendingFocus({ channelId: m.channelId, programId: m.program.id })
                    }}
                    className="flex w-full flex-col gap-0.5 rounded-md px-2 py-1.5 text-left hover:bg-muted/40"
                  >
                    <span className="truncate text-sm" title={m.program.title}>{m.program.title}</span>
                    <span className="text-xs text-muted-foreground">
                      {m.channelName} · {dayLabel(m.day)} {timeText(m.program.startTime)}
                    </span>
                  </button>
                ))}
              </PopoverContent>
            </Popover>
          )}
          <Popover
            open={indexOpen}
            onOpenChange={(open) => {
              setIndexOpen(open)
              if (open) setIndexQuery('')
            }}
          >
            <PopoverTrigger asChild>
              <Button variant="outline" size="sm" className="gap-2">
                <List className="h-4 w-4" />
                频道索引
              </Button>
            </PopoverTrigger>
            <PopoverContent
              align="end"
              className="w-72 p-2"
              onOpenAutoFocus={(event) => {
                event.preventDefault()
                requestAnimationFrame(() => indexSearchRef.current?.focus())
              }}
            >
              <div className="relative mb-1">
                <Search className="pointer-events-none absolute left-2 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted-foreground" />
                <Input
                  ref={indexSearchRef}
                  value={indexQuery}
                  onChange={(event) => setIndexQuery(event.target.value)}
                  placeholder="搜索频道..."
                  className="h-8 pl-7 text-xs"
                />
              </div>
              <div className="max-h-80 overflow-y-auto">
                {filteredChannels.length === 0 ? (
                  <div className="px-2 py-3 text-center text-xs text-muted-foreground">未找到匹配的频道</div>
                ) : (
                  filteredChannels.map((col) => (
                    <button
                      key={col.channelId}
                      type="button"
                      onClick={() => {
                        setIndexOpen(false)
                        jumpToChannel(col.channelId)
                      }}
                      className="flex w-full items-center gap-2 rounded-md px-2 py-1.5 text-left text-sm hover:bg-muted/40"
                    >
                      <span className="truncate" title={col.channelName}>{col.channelName}</span>
                      <span className="ml-auto flex-none text-xs text-muted-foreground">
                        {col.programs.length} 档
                      </span>
                    </button>
                  ))
                )}
              </div>
            </PopoverContent>
          </Popover>
        </div>
      </div>

      {columns.length === 0 ? (
        <div className="flex min-h-0 flex-1 flex-col items-center justify-center gap-2 rounded-lg border border-dashed px-4 text-center text-sm text-muted-foreground">
          <CalendarX className="h-8 w-8" aria-hidden="true" />
          <span>暂无节目表数据</span>
          <span className="text-xs">请确认已配置 EPG 源，然后点击右上角“刷新节目表”。</span>
        </div>
      ) : (
        <div className="relative flex min-h-0 flex-1">
          <div
            ref={scrollRef}
            onScroll={updateArrows}
            className="relative h-full min-h-0 flex-1 overflow-auto overscroll-contain"
          >
            <div
              className="relative"
              style={{
                width: channelWidth + TIMELINE_WIDTH,
                height: HEADER_HEIGHT + rowVirtualizer.getTotalSize(),
              }}
            >
              <TimeHeader channelWidth={channelWidth} displayDay={displayDay} />
              <div
                className="pointer-events-none absolute bottom-0 top-0"
                style={{ left: channelWidth, width: TIMELINE_WIDTH }}
              >
                {Array.from({ length: 25 }, (_, hour) => (
                  <div
                    key={hour}
                    className="absolute bottom-0 top-0 w-px bg-border/40"
                    style={{ left: hour * 60 * PX_PER_MINUTE }}
                  />
                ))}
              </div>
              {rowVirtualizer.getVirtualItems().map((virtualItem) => {
                const col = columns[virtualItem.index]
                if (!col) return null
                return (
                  <div
                    key={col.channelId}
                    data-index={virtualItem.index}
                    className="absolute left-0 w-full"
                    style={{ top: HEADER_HEIGHT + virtualItem.start, height: ROW_HEIGHT }}
                  >
                    <ChannelRow
                      col={col}
                      channelWidth={channelWidth}
                      displayDay={displayDay}
                      now={now}
                      searching={searching}
                      query={query}
                      reservedProgramIds={reservedProgramIds}
                      matched={matchedByChannel.get(col.channelId)}
                      highlighted={highlightId === col.channelId}
                      onNavigate={navigateToChannel}
                    />
                  </div>
                )
              })}
              <CurrentTimeLine displayDay={displayDay} channelWidth={channelWidth} />
            </div>
          </div>

          {!atStart && (
            <button
              type="button"
              aria-label="向左翻页"
              onClick={() => page(-1)}
              className="absolute left-0 top-1/2 z-40 hidden h-16 w-9 -translate-y-1/2 items-center justify-center rounded-r-lg border border-border bg-background/80 text-lg text-foreground backdrop-blur-sm sm:flex"
            >
              ‹
            </button>
          )}
          {!atEnd && (
            <button
              type="button"
              aria-label="向右翻页"
              onClick={() => page(1)}
              className="absolute right-0 top-1/2 z-40 hidden h-16 w-9 -translate-y-1/2 items-center justify-center rounded-l-lg border border-border bg-background/80 text-lg text-foreground backdrop-blur-sm sm:flex"
            >
              ›
            </button>
          )}
        </div>
      )}
    </div>
  )
}
