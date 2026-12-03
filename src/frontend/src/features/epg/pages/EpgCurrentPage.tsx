import { memo, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { CalendarX, List, Search } from 'lucide-react'
import { useAppContext } from '../../../app/context'
import { useNow } from '../../shared/now-context'
import { getEpgAllPrograms } from '../../../services/api'
import RecordProgramButton from '../components/RecordProgramButton'
import { isActiveTask, matchRecordingChannel, namesRelated } from '../lib/recording'
import { getRecordingSourceMode } from '../../shared/recording-source'
import Loading from '../../shared/Loading'
import type { EpgProgram } from '../types/epg'
import { cn } from '@/lib/utils'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'

const COLUMN_WIDTH = 'w-[240px] sm:w-[264px]'

type GridProgram = {
  start: Date
  end: Date
  program: EpgProgram
}

type GridColumn = {
  channelId: string
  channelName: string
  iconUrl?: string
  programs: GridProgram[]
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

const dayLabel = (day: string) => `${day.slice(5, 7)}月${day.slice(8, 10)}日`

type ProgramCellProps = {
  p: GridProgram
  isCurrent: boolean
  isPast: boolean
  searching: boolean
  isMatch: boolean
  reserved: boolean
  prefillChannelId: number | undefined
  /** 仅正在播出的卡片提供，其余为 undefined 以保持 props 稳定 */
  progress?: { pct: number; remaining: number }
}

// 单个节目卡片。只有“正在播出”卡片的 progress 随每秒 tick 变化，
// 其余卡片的 props 在数据/搜索词不变时全部稳定，memo 可跳过绝大多数每秒重渲染。
const ProgramCell = memo(function ProgramCell({
  p,
  isCurrent,
  isPast,
  searching,
  isMatch,
  reserved,
  prefillChannelId,
  progress,
}: ProgramCellProps) {
  const pct = progress?.pct ?? 0
  const remaining = progress?.remaining ?? 0
  return (
    <div className="mb-1" data-program-id={p.program.id} data-current={isCurrent ? 'true' : undefined}>
      <div
        className={cn(
          'rounded-md border px-2 py-1.5',
          searching
            ? isMatch
              ? 'border-amber-500/60 bg-amber-500/10'
              : 'border-transparent opacity-15'
            : isCurrent
              ? 'border-primary/20 bg-primary/5'
              : isPast
                ? 'border-transparent opacity-40'
                : 'border-transparent hover:border-border hover:bg-muted/30',
        )}
      >
        <div className="flex items-baseline gap-2">
          <span className="flex-none font-mono text-xs text-muted-foreground">{timeText(p.start)}</span>
          <span
            className={cn('truncate text-[13px]', isCurrent && 'font-semibold text-primary')}
            title={p.program.title}
          >
            {p.program.title}
          </span>
          <span className="ml-auto flex flex-none items-center">
            <RecordProgramButton program={p.program} compact isPast={isPast} reserved={reserved} prefillChannelId={prefillChannelId} />
          </span>
          {isCurrent && <Badge className="h-5 flex-none px-1 py-0 text-[10px]">正在播出</Badge>}
        </div>
        {isCurrent && (
          <div className="mt-1.5">
            <div className="h-1.5 overflow-hidden rounded-full bg-muted">
              <div className="h-full bg-primary" style={{ width: `${pct}%` }} />
            </div>
            <div className="mt-1 text-right text-[11px] text-muted-foreground">剩余 {remaining} 分钟</div>
          </div>
        )}
      </div>
    </div>
  )
})

export default function EpgCurrentPage() {
  const { channels, tasks } = useAppContext()
  const now = useNow().getTime()
  const navigate = useNavigate()
  const [columns, setColumns] = useState<GridColumn[]>([])
  const [loading, setLoading] = useState(true)
  const scrollRef = useRef<HTMLDivElement>(null)
  const indexSearchRef = useRef<HTMLInputElement>(null)
  const [atStart, setAtStart] = useState(true)
  const [atEnd, setAtEnd] = useState(false)
  const [indexOpen, setIndexOpen] = useState(false)
  const [indexQuery, setIndexQuery] = useState('')
  const [highlightId, setHighlightId] = useState<string | null>(null)
  const [programQuery, setProgramQuery] = useState('')
  const [viewDate, setViewDate] = useState<string | null>(null)
  const [crossOpen, setCrossOpen] = useState(false)
  const [pendingFocus, setPendingFocus] = useState<{ channelId: string; programId: string } | null>(null)

  const load = useCallback(async () => {
    try {
      const data = await getEpgAllPrograms()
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
          programs,
        }
      })
      setColumns(mapped)
    } catch {
      // 数据源未就绪时保持空状态，由下方自愈轮询重试
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => {
    void load()
  }, [load])

  const totalPrograms = useMemo(
    () => columns.reduce((sum, col) => sum + col.programs.length, 0),
    [columns],
  )

  // 空数据自愈：数据源未就绪时每 5 秒重试，拿到数据后停止
  const waiting = columns.length === 0 || totalPrograms === 0
  useEffect(() => {
    if (!waiting || loading) return
    const timer = setInterval(() => void load(), 5000)
    return () => clearInterval(timer)
  }, [waiting, loading, load])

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

  // 每列的录制频道匹配结果（列名固定 → 匹配结果按数据加载缓存，供卡片预填）
  const matchedByChannel = useMemo(() => {
    const map = new Map<string, { channel: (typeof channels)[number]; catchup: boolean }>()
    for (const col of columns) {
      const matched = matchRecordingChannel(col.channelName, channels)
      if (matched != null) {
        map.set(col.channelId, { channel: matched, catchup: getRecordingSourceMode(matched.url) === 'catchup' })
      }
    }
    return map
  }, [columns, channels])

  // 已有预约中任务的节目集合：tasks 变化时重算，卡片按节目 id 命中。
  // 频道匹配复用 matchedByChannel（避免每个节目重复做全频道名归一化）；
  // 无活动任务时直接短路。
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

  // 跨天结果点击后：等网格切到对应日期渲染，再把该节目滚动到列中心
  useEffect(() => {
    if (!pendingFocus || !viewDate) return
    // 直接在 effect 内滚动：DOM 已提交可同步测量；不能用 rAF，后台标签页不会触发导致跳转失效
    const header = scrollRef.current?.querySelector(
      `[data-channel-header="${pendingFocus.channelId}"]`,
    ) as HTMLElement | null
    if (header) scrollRef.current!.scrollLeft = Math.max(0, header.offsetLeft - 8)

    const col = scrollRef.current?.querySelector(
      `[data-channel-col="${CSS.escape(pendingFocus.channelId)}"]`,
    )
    const node = col?.querySelector(`[data-program-id="${pendingFocus.programId}"]`)
    if (col && node) {
      const nodeTop = node.getBoundingClientRect().top - col.getBoundingClientRect().top
      col.scrollTop += nodeTop - col.clientHeight / 2
      setHighlightId(pendingFocus.channelId)
      window.setTimeout(() => setHighlightId((v) => (v === pendingFocus.channelId ? null : v)), 2200)
    }
    setPendingFocus(null)
  }, [pendingFocus, viewDate, columns])

  // 数据就绪后，把每列滚动到当前正在播出的节目位置（仅列内纵向滚动）
  useEffect(() => {
    if (columns.length === 0 || totalPrograms === 0 || searching) return
    // 直接触发（后台标签页 rAF 不触发会让定位失效）
    scrollRef.current
      ?.querySelectorAll('[data-current="true"]')
      .forEach((node) => {
        const column = node.closest('[data-channel-col]')
        if (!column) return
        const nodeTop = node.getBoundingClientRect().top - column.getBoundingClientRect().top
        column.scrollTop += nodeTop - column.clientHeight / 2
      })
  }, [columns, totalPrograms, searching])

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

  // 频道索引跳转：瞬时定位（64 列的重渲染会阻塞平滑滚动动画，导致停在半路）
  const jumpToChannel = useCallback((channelId: string) => {
    const el = scrollRef.current
    if (!el) return
    const header = el.querySelector(`[data-channel-header="${channelId}"]`) as HTMLElement | null
    if (!header) return
    el.scrollTo({ left: Math.max(0, header.offsetLeft - 8) })
    setHighlightId(channelId)
    window.setTimeout(() => setHighlightId((value) => (value === channelId ? null : value)), 2200)
  }, [])

  if (loading && columns.length === 0) {
    return <Loading tip="正在加载节目表..." />
  }

  return (
    <div className="flex h-full min-h-0 flex-col">
      <div className="flex flex-none flex-wrap items-center justify-between gap-2 pb-3">
        <h2 className="text-sm font-semibold text-muted-foreground">
          当前播放
          <span className="ml-3 hidden font-normal lg:inline">
            频道横向排列，每列是该频道的今日节目；左右箭头翻页，触控板可直接滑动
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
                // autoFocus 属性会与 Radix 焦点管理冲突导致浮层开启即关闭，改为手动聚焦搜索框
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
          className="relative h-full min-h-0 flex-1 overflow-x-auto overflow-y-hidden"
        >
          <div className="flex h-full min-w-max flex-col">
            <div className="z-10 flex flex-none border-b-2 border-border bg-background">
              {columns.map((col) => (
                <button
                  key={col.channelId}
                  type="button"
                  data-channel-header={col.channelId}
                  onClick={() => navigate(`/epg/channels/${col.channelId}`)}
                  title="打开频道节目表"
                  className={cn(
                    COLUMN_WIDTH,
                    'flex flex-none items-center gap-2 border-l border-border/60 px-3 py-2 text-left first:border-l-0 hover:bg-muted/30',
                    highlightId === col.channelId && 'bg-primary/15 ring-1 ring-inset ring-primary/60',
                  )}
                >
                  {col.iconUrl ? (
                    <img
                      src={col.iconUrl}
                      alt=""
                      className="h-7 w-7 flex-none rounded-md object-contain"
                    />
                  ) : (
                    <span className="flex h-7 w-7 flex-none items-center justify-center rounded-md bg-muted text-xs font-semibold text-muted-foreground">
                      {col.channelName.charAt(0)}
                    </span>
                  )}
                  <span className="truncate text-sm font-semibold" title={col.channelName}>{col.channelName}</span>
                </button>
              ))}
            </div>

            <div className="flex min-h-0 flex-1">
              {columns.map((col) => {
                const dayPrograms = col.programs.filter((p) => dayKey(p.start) === displayDay)
                const currentIdx = dayPrograms.findIndex(
                  (p) => p.start.getTime() <= now && now < p.end.getTime(),
                )
                return (
                  <div
                    key={`${col.channelId}-${displayDay}`}
                    data-channel-col={col.channelId}
                    className={cn(
                      COLUMN_WIDTH,
                      'flex-none overflow-y-auto border-l border-border/60 px-1.5 py-2 first:border-l-0',
                    )}
                  >
                    {dayPrograms.length === 0 ? (
                      <div className="px-2 py-1.5 text-xs text-muted-foreground">暂无节目信息</div>
                    ) : (
                      dayPrograms.map((p, index) => {
                        const isCurrent = index === currentIdx && !viewDate
                        const isPast = p.end.getTime() <= now
                        const isMatch = searching && p.program.title.toLowerCase().includes(query)
                        const matched = matchedByChannel.get(col.channelId)
                        // 回看预填只在匹配频道支持回放时提供；未来节目直接预填匹配频道
                        const prefillChannelId =
                          matched == null
                            ? undefined
                            : isPast && !matched.catchup
                              ? undefined
                              : matched.channel.id
                        return (
                          <ProgramCell
                            key={p.program.id}
                            p={p}
                            isCurrent={isCurrent}
                            isPast={isPast}
                            searching={searching}
                            isMatch={isMatch}
                            reserved={reservedProgramIds.has(p.program.id)}
                            prefillChannelId={prefillChannelId}
                            progress={
                              isCurrent
                                ? {
                                    pct:
                                      p.end.getTime() > p.start.getTime()
                                        ? Math.min(
                                            100,
                                            Math.max(
                                              0,
                                              Math.round(
                                                ((now - p.start.getTime()) /
                                                  (p.end.getTime() - p.start.getTime())) *
                                                  100,
                                              ),
                                            ),
                                          )
                                        : 0,
                                    remaining: Math.max(0, Math.round((p.end.getTime() - now) / 60000)),
                                  }
                                : undefined
                            }
                          />
                        )
                      })
                    )}
                  </div>
                )
              })}
            </div>
          </div>
        </div>

        {!atStart && (
          <button
            type="button"
            aria-label="向左翻页"
            onClick={() => page(-1)}
            className="absolute left-0 top-1/2 z-20 flex h-16 w-9 -translate-y-1/2 items-center justify-center rounded-r-lg border border-border bg-background/80 text-lg text-foreground backdrop-blur-sm"
          >
            ‹
          </button>
        )}
        {!atEnd && (
          <button
            type="button"
            aria-label="向右翻页"
            onClick={() => page(1)}
            className="absolute right-0 top-1/2 z-20 flex h-16 w-9 -translate-y-1/2 items-center justify-center rounded-l-lg border border-border bg-background/80 text-lg text-foreground backdrop-blur-sm"
          >
            ›
          </button>
        )}
      </div>
      )}
    </div>
  )
}
