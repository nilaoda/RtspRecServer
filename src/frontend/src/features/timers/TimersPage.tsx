import { useState } from 'react'
import { CalendarClock, Plus, Trash2, Pencil } from 'lucide-react'
import { useAppContext } from '../../app/context'
import { useNow } from '../shared/now-context'
import type { RecordingTimer, TimerUpsertPayload } from '../../types'
import { formatDateTime } from '../shared/format'
import PageHeader from '../shared/PageHeader'
import { ChannelProtocolBadge } from '@/components/channel-protocol-badge'
import { nextWindowAt, describeWeekdays } from './lib/window'
import TimerFormDialog from './TimerFormDialog'

import { AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from '@/components/ui/alert-dialog'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Card, CardContent } from '@/components/ui/card'
import { Switch } from '@/components/ui/switch'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'

const toUpsertPayload = (timer: RecordingTimer, enabled: boolean): TimerUpsertPayload => ({
  name: timer.name,
  channelId: timer.channelId,
  startTime: timer.startTime,
  endTime: timer.endTime,
  weekdays: timer.weekdays,
  preOffsetMinutes: timer.preOffsetMinutes,
  postOffsetMinutes: timer.postOffsetMinutes,
  startDate: timer.startDate ?? null,
  endDate: timer.endDate ?? null,
  enabled,
})

const TimersPage = () => {
  const { timers, channels, updateTimer, deleteTimer } = useAppContext()
  const now = useNow()
  const [formOpen, setFormOpen] = useState(false)
  const [editing, setEditing] = useState<RecordingTimer | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<RecordingTimer | null>(null)

  const openCreate = () => {
    setEditing(null)
    setFormOpen(true)
  }

  const openEdit = (timer: RecordingTimer) => {
    setEditing(timer)
    setFormOpen(true)
  }

  const handleToggleEnabled = async (timer: RecordingTimer, enabled: boolean) => {
    await updateTimer(timer.id, toUpsertPayload(timer, enabled))
  }

  const handleDelete = async () => {
    if (!deleteTarget) return
    await deleteTimer(deleteTarget.id)
    setDeleteTarget(null)
  }

  const channelExists = (timer: RecordingTimer) => channels.some((channel) => channel.id === timer.channelId)

  return (
    <div className="space-y-5">
      <PageHeader
        title="定时规则"
        description="按星期和时间窗口自动创建录制任务，未来三天的计划会显示在任务列表中；命中窗口时若已有同频道任务则跳过。"
        actions={(
          <Button onClick={openCreate} className="w-full sm:w-auto">
            <Plus className="h-4 w-4" />
            新建定时规则
          </Button>
        )}
      />

      {timers.length === 0 ? (
        <Card>
          <CardContent className="flex flex-col items-center justify-center gap-3 py-14 text-center">
            <span className="grid h-12 w-12 place-items-center rounded-xl border border-border bg-muted/40 text-muted-foreground">
              <CalendarClock className="h-5 w-5" />
            </span>
            <div>
              <p className="text-sm font-medium text-foreground">暂无定时规则</p>
              <p className="mt-1 text-xs text-muted-foreground">点击右上角「新建定时规则」按星期和时间窗口自动录制。</p>
            </div>
          </CardContent>
        </Card>
      ) : (
        <Card className="overflow-hidden">
          <CardContent className="p-0">
            <div className="hidden overflow-x-auto lg:block">
              <Table>
                <TableHeader>
                  <TableRow>
                    <TableHead>规则</TableHead>
                    <TableHead>时间窗口</TableHead>
                    <TableHead>重复</TableHead>
                    <TableHead>余量</TableHead>
                    <TableHead>下次执行</TableHead>
                    <TableHead>上次触发</TableHead>
                    <TableHead>启用</TableHead>
                    <TableHead className="text-right">操作</TableHead>
                  </TableRow>
                </TableHeader>
                <TableBody>
                  {timers.map((timer) => {
                    const next = timer.enabled ? nextWindowAt(timer, now) : null
                    return (
                      <TableRow key={timer.id} className={timer.enabled ? undefined : 'opacity-60'}>
                        <TableCell>
                          <div className="flex flex-col gap-1 min-w-0">
                            <span className="font-medium">{timer.name}</span>
                            <span className="flex items-center gap-1.5 text-xs text-muted-foreground">
                              <span className="truncate">{timer.channelName}</span>
                              {channelExists(timer) ? (
                                <ChannelProtocolBadge url={timer.url} />
                              ) : (
                                <Badge variant="destructive" className="text-[10px] px-1 py-0">频道缺失</Badge>
                              )}
                            </span>
                          </div>
                        </TableCell>
                        <TableCell className="font-mono text-sm whitespace-nowrap">
                          {timer.startTime} - {timer.endTime}
                        </TableCell>
                        <TableCell>
                          <Badge variant="secondary">{describeWeekdays(timer.weekdays)}</Badge>
                        </TableCell>
                        <TableCell className="text-xs text-muted-foreground whitespace-nowrap">
                          {timer.preOffsetMinutes === 0 && timer.postOffsetMinutes === 0
                            ? '—'
                            : `提前 ${timer.preOffsetMinutes} / 延后 ${timer.postOffsetMinutes}`}
                        </TableCell>
                        <TableCell className="text-sm whitespace-nowrap">
                          {next ? formatDateTime(next) : '—'}
                        </TableCell>
                        <TableCell className="text-sm text-muted-foreground whitespace-nowrap">
                          {timer.lastTriggeredAt ? formatDateTime(new Date(timer.lastTriggeredAt)) : '—'}
                        </TableCell>
                        <TableCell>
                          <Switch
                            checked={timer.enabled}
                            onCheckedChange={(checked) => handleToggleEnabled(timer, checked)}
                            aria-label={`启用 ${timer.name}`}
                          />
                        </TableCell>
                        <TableCell className="text-right">
                          <div className="flex justify-end gap-1">
                            <Button variant="ghost" size="icon" title="编辑规则" onClick={() => openEdit(timer)}>
                              <Pencil className="h-4 w-4" />
                            </Button>
                            <Button
                              variant="ghost"
                              size="icon"
                              title="删除规则"
                              className="text-destructive hover:text-destructive"
                              onClick={() => setDeleteTarget(timer)}
                            >
                              <Trash2 className="h-4 w-4" />
                            </Button>
                          </div>
                        </TableCell>
                      </TableRow>
                    )
                  })}
                </TableBody>
              </Table>
            </div>
            <div className="divide-y lg:hidden">
              {timers.map((timer) => {
                const next = timer.enabled ? nextWindowAt(timer, now) : null
                const hasOffset = timer.preOffsetMinutes !== 0 || timer.postOffsetMinutes !== 0
                return (
                  <div key={timer.id} className={timer.enabled ? 'space-y-3 p-4' : 'space-y-3 p-4 opacity-60'}>
                    <div className="flex items-start justify-between gap-3">
                      <div className="min-w-0">
                        <div className="truncate font-medium" title={timer.name}>{timer.name}</div>
                        <div className="mt-1 flex flex-wrap items-center gap-1.5 text-xs text-muted-foreground">
                          <span className="truncate">{timer.channelName}</span>
                          {channelExists(timer) ? (
                            <ChannelProtocolBadge url={timer.url} />
                          ) : (
                            <Badge variant="destructive" className="px-1 py-0 text-[10px]">频道缺失</Badge>
                          )}
                        </div>
                      </div>
                      <Switch
                        checked={timer.enabled}
                        onCheckedChange={(checked) => handleToggleEnabled(timer, checked)}
                        aria-label={`启用 ${timer.name}`}
                      />
                    </div>

                    <div className="grid grid-cols-2 gap-3 text-xs">
                      <div className="space-y-1">
                        <div className="text-muted-foreground">时间窗口</div>
                        <div className="font-mono whitespace-nowrap">{timer.startTime} - {timer.endTime}</div>
                        <div className="text-muted-foreground">
                          {hasOffset ? `提前 ${timer.preOffsetMinutes} / 延后 ${timer.postOffsetMinutes}` : '无余量'}
                        </div>
                      </div>
                      <div className="space-y-1">
                        <div className="text-muted-foreground">重复</div>
                        <div>
                          <Badge variant="secondary">{describeWeekdays(timer.weekdays)}</Badge>
                        </div>
                      </div>
                    </div>

                    <div className="grid grid-cols-2 gap-3 text-xs">
                      <div className="space-y-1">
                        <div className="text-muted-foreground">下次执行</div>
                        <div className="whitespace-nowrap">{next ? formatDateTime(next) : '—'}</div>
                      </div>
                      <div className="space-y-1">
                        <div className="text-muted-foreground">上次触发</div>
                        <div className="whitespace-nowrap text-muted-foreground">
                          {timer.lastTriggeredAt ? formatDateTime(new Date(timer.lastTriggeredAt)) : '—'}
                        </div>
                      </div>
                    </div>

                    <div className="flex justify-end gap-1">
                      <Button variant="ghost" size="sm" className="h-8" onClick={() => openEdit(timer)}>
                        <Pencil className="mr-1.5 h-4 w-4" />
                        编辑
                      </Button>
                      <Button
                        variant="ghost"
                        size="sm"
                        className="h-8 text-destructive hover:text-destructive"
                        onClick={() => setDeleteTarget(timer)}
                      >
                        <Trash2 className="mr-1.5 h-4 w-4" />
                        删除
                      </Button>
                    </div>
                  </div>
                )
              })}
            </div>
          </CardContent>
        </Card>
      )}

      <TimerFormDialog open={formOpen} onOpenChange={setFormOpen} editing={editing} />

      <AlertDialog open={deleteTarget != null} onOpenChange={(open) => !open && setDeleteTarget(null)}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>删除定时规则</AlertDialogTitle>
            <AlertDialogDescription>
              确定删除规则「{deleteTarget?.name}」？该规则生成的待录任务会一并取消，录制中及历史任务会保留。
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>取消</AlertDialogCancel>
            <AlertDialogAction onClick={handleDelete}>删除</AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  )
}

export default TimersPage
