import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { List, Search } from 'lucide-react'
import { useEpgContext } from '../context/useEpgContext'
import { getEpgAllPrograms } from '../../../services/api'
import RecordProgramButton from '../components/RecordProgramButton'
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

const dayKey = (d: Date) =>
  `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`

const timeText = (d: Date) =>
  `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`

export default function EpgCurrentPage() {
  const { now } = useEpgContext()
  const navigate = useNavigate()
  const [columns, setColumns] = useState<GridColumn[]>([])
  const [loading, setLoading] = useState(true)
  const scrollRef = useRef<HTMLDivElement>(null)
  const [atStart, setAtStart] = useState(true)
  const [atEnd, setAtEnd] = useState(false)
  const [indexOpen, setIndexOpen] = useState(false)
  const [indexQuery, setIndexQuery] = useState('')
  const [highlightId, setHighlightId] = useState<string | null>(null)
  const indexSearchRef = useRef<HTMLInputElement>(null)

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

  // 频道索引搜索：按名称子串过滤（忽略大小写）
  const filteredColumns = useMemo(() => {
    const query = indexQuery.trim().toLowerCase()
    if (!query) return columns
    return columns.filter((col) => col.channelName.toLowerCase().includes(query))
  }, [columns, indexQuery])

  // 空数据自愈：数据源未就绪时每 5 秒重试，拿到数据后停止
  const waiting = columns.length === 0 || totalPrograms === 0
  useEffect(() => {
    if (!waiting || loading) return
    const timer = setInterval(() => void load(), 5000)
    return () => clearInterval(timer)
  }, [waiting, loading, load])

  // 数据就绪后，把每列滚动到当前正在播出的节目位置（仅列内纵向滚动）
  useEffect(() => {
    if (columns.length === 0 || totalPrograms === 0) return
    const frame = requestAnimationFrame(() => {
      scrollRef.current
        ?.querySelectorAll('[data-current="true"]')
        .forEach((node) => {
          // 只滚列容器自身，横向位置保持不变（scrollIntoView 会把横向容器也带跑）
          const column = node.closest('[data-col-scroll="true"]')
          if (!column) return
          const nodeTop = node.getBoundingClientRect().top - column.getBoundingClientRect().top
          column.scrollTop += nodeTop - column.clientHeight / 2
        })
    })
    return () => cancelAnimationFrame(frame)
  }, [columns, totalPrograms])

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

  // 跳转到指定频道列并短暂高亮，方便从索引快速定位
  const jumpToChannel = useCallback((channelId: string) => {
    const el = scrollRef.current
    if (!el) return
    const header = el.querySelector(`[data-channel-header="${channelId}"]`) as HTMLElement | null
    if (!header) return
    // 索引跳转用瞬时定位：64 列的重渲染会阻塞平滑滚动动画，导致停在半路
    el.scrollTo({ left: Math.max(0, header.offsetLeft - 8) })
    setHighlightId(channelId)
    window.setTimeout(() => setHighlightId((value) => (value === channelId ? null : value)), 2200)
  }, [])

  const today = dayKey(new Date(now))

  if (loading && columns.length === 0) {
    return <Loading tip="正在加载节目表..." />
  }

  return (
    <div className="flex h-full min-h-0 flex-col">
      <div className="flex flex-none items-center justify-between pb-3">
        <h2 className="text-sm font-semibold text-muted-foreground">
          当前播放
          <span className="ml-3 hidden font-normal sm:inline">
            频道横向排列，每列是该频道的今日节目；左右箭头翻页，触控板可直接滑动
          </span>
        </h2>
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
                onKeyDown={(event) => {
                  if (event.key !== 'Enter') return
                  const first = filteredColumns[0]
                  if (first) {
                    setIndexOpen(false)
                    jumpToChannel(first.channelId)
                  }
                }}
              />
            </div>
            <div className="max-h-80 overflow-y-auto">
              {filteredColumns.length === 0 ? (
                <div className="px-2 py-3 text-center text-xs text-muted-foreground">未找到匹配的频道</div>
              ) : (
                filteredColumns.map((col) => (
                  <button
                    key={col.channelId}
                    type="button"
                    onClick={() => {
                      setIndexOpen(false)
                      jumpToChannel(col.channelId)
                    }}
                    className="flex w-full items-center gap-2 rounded-md px-2 py-1.5 text-left text-sm hover:bg-muted/40"
                  >
                    <span className="truncate">{col.channelName}</span>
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
                  <span className="truncate text-sm font-semibold">{col.channelName}</span>
                </button>
              ))}
            </div>

            <div className="flex min-h-0 flex-1">
              {columns.map((col) => {
                const todayPrograms = col.programs.filter((p) => dayKey(p.start) === today)
                const currentIdx = todayPrograms.findIndex(
                  (p) => p.start.getTime() <= now && now < p.end.getTime(),
                )
                return (
                  <div
                    key={col.channelId}
                    data-col-scroll="true"
                    className={cn(
                      COLUMN_WIDTH,
                      'flex-none overflow-y-auto border-l border-border/60 px-1.5 py-2 first:border-l-0',
                    )}
                  >
                    {todayPrograms.length === 0 ? (
                      <div className="px-2 py-1.5 text-xs text-muted-foreground">暂无节目信息</div>
                    ) : (
                      todayPrograms.map((p, index) => {
                        const isCurrent = index === currentIdx
                        const isPast = p.end.getTime() <= now
                        const remaining = Math.max(0, Math.round((p.end.getTime() - now) / 60000))
                        const pct =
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
                            : 0
                        return (
                          <div
                            key={p.program.id}
                            data-current={isCurrent ? 'true' : undefined}
                            className="mb-1"
                          >
                            <div
                              className={cn(
                                'flex items-baseline gap-2 rounded-md border px-2 py-1.5',
                                isCurrent
                                  ? 'border-primary/20 bg-primary/5'
                                  : isPast
                                    ? 'border-transparent opacity-40'
                                    : 'border-transparent hover:border-border hover:bg-muted/30',
                              )}
                            >
                              <span className="flex-none font-mono text-xs text-muted-foreground">
                                {timeText(p.start)}
                              </span>
                              <span
                                className={cn(
                                  'truncate text-[13px]',
                                  isCurrent && 'font-semibold text-primary',
                                )}
                              >
                                {p.program.title}
                              </span>
                              <span className="ml-auto flex flex-none items-center">
                                <RecordProgramButton
                                  program={p.program}
                                  channelName={col.channelName}
                                  compact
                                />
                              </span>
                              {isCurrent && (
                                <Badge className="h-5 flex-none px-1 py-0 text-[10px]">正在播出</Badge>
                              )}
                            </div>
                            {isCurrent && (
                              <div className="px-2 pb-1">
                                <div className="h-1.5 overflow-hidden rounded-full bg-muted">
                                  <div className="h-full bg-primary" style={{ width: `${pct}%` }} />
                                </div>
                                <div className="mt-1 text-right text-[11px] text-muted-foreground">
                                  剩余 {remaining} 分钟
                                </div>
                              </div>
                            )}
                          </div>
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
    </div>
  )
}
