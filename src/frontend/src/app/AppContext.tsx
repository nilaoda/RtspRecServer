import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useLocation } from 'react-router-dom'
import { toast } from 'sonner'
import type { AppConfig, AutoRecUpsertPayload, ChannelConfig, CreateTaskPayload, RecordingFileDeleteResult, RecordingTaskDto, SystemStatus, TaskErrorLogEntry, TaskErrorLogMessage, TimerUpsertPayload, UpdateTaskEndTimePayload, UpdateTaskTimePayload } from '../types'
import {
  addChannel,
  ApiRequestError,
  clearTaskErrorLog as clearTaskErrorLogApi,
  createAutoRecRule as createAutoRecRuleApi,
  createTask,
  createTimer as createTimerApi,
  deleteAutoRecRule as deleteAutoRecRuleApi,
  deleteTask,
  deleteTasks as deleteTasksApi,
  deleteRecordings as deleteRecordingsApi,
  deleteTimer as deleteTimerApi,
  followAutoRecTask as followAutoRecTaskApi,
  getActiveTasks,
  getAutoRecRules,
  getChannels,
  getChannelProfiles,
  getConfig,
  getRecordings,
  getRecordingMediaInfo,
  getSystemStatus,
  getTaskErrorLog,
  getTaskMediaInfo,
  getTimers,
  removeChannel,
  stopTask,
  stopTasks as stopTasksApi,
  syncAutoRecRules as syncAutoRecRulesApi,
  updateAutoRecRule as updateAutoRecRuleApi,
  updateChannel,
  updateConfig,
  updateTimer as updateTimerApi,
  updateTaskEndTime as updateTaskEndTimeApi,
  updateTaskTime as updateTaskTimeApi,
} from '../services/api'
import type { UpdateConfigPayload } from '../services/api'
import { connectWebSocket } from '../services/ws'
import { AppContext, type AppContextValue } from './context'
import { useTheme } from '@/components/theme-context'
import { isActiveTask } from '../features/epg/lib/recording'
import { getRecordingBitrateKbps, normalizeStatus } from '../features/shared/recording-task'
import NowContextProvider from '../features/shared/now-context'

const CLIENT_ERROR_LOG_LIMIT = 50_000

const mergeTaskErrorEntries = (previous: TaskErrorLogEntry[], incoming: TaskErrorLogEntry[]) => {
  const byId = new Map(previous.map((entry) => [entry.id, entry]))
  for (const entry of incoming) {
    const existing = byId.get(entry.id)
    if (!existing || entry.revision >= existing.revision) {
      byId.set(entry.id, entry)
    }
  }
  return Array.from(byId.values()).sort((left, right) => left.id - right.id).slice(-CLIENT_ERROR_LOG_LIMIT)
}

const mergeActiveTasks = (tasks: RecordingTaskDto[], updates: Iterable<RecordingTaskDto>) => {
  const byId = new Map(tasks.map((task) => [task.id, task]))
  let added = false
  let scheduleChanged = false
  for (const task of updates) {
    if (isActiveTask(task)) {
      const previous = byId.get(task.id)
      if (!previous) added = true
      // 在合并推送时只比较变化的任务，不为每次写入进度重新序列化全部预约。
      if (!previous || normalizeStatus(previous.status) !== normalizeStatus(task.status) ||
        previous.startTime !== task.startTime || previous.endTime !== task.endTime || previous.startedAt !== task.startedAt ||
        previous.isLive !== task.isLive || previous.channelSourceKey !== task.channelSourceKey || previous.isSkipped !== task.isSkipped) {
        scheduleChanged = true
      }
      byId.set(task.id, task)
    } else if (byId.delete(task.id)) {
      scheduleChanged = true
    }
  }
  return { tasks: Array.from(byId.values()), added, scheduleChanged }
}

// 路由切换、恢复焦点和写操作都可能发起刷新，只接受最后一次请求的结果。
function usePageData<T>(load: () => Promise<T>, initial: T, errorMessage?: string) {
  const [data, setData] = useState(initial)
  const [status, setStatus] = useState<'loading' | 'ready' | 'error'>('loading')
  const latest = useRef(0)
  const reload = useCallback(async () => {
    const request = ++latest.current
    try {
      const result = await load()
      if (latest.current !== request) return
      setData(result)
      setStatus('ready')
    } catch {
      if (latest.current !== request) return
      setStatus('error')
      if (errorMessage) toast.error(errorMessage)
    }
  }, [load, errorMessage])
  return [data, reload, status] as const
}

export const AppProvider = ({ children }: { children: React.ReactNode }) => {
  const { pathname } = useLocation()
  const path = pathname.toLowerCase().replace(/\/+$/, '') || '/'
  const page = path === '/epg/current' || path.startsWith('/epg/channels/') ? '/epg' : path
  const [{ tasks, historyTotal, taskRevision, scheduleRevision }, setTaskState] = useState({
    tasks: [] as RecordingTaskDto[],
    historyTotal: 0,
    taskRevision: 0,
    scheduleRevision: 0,
  })
  const taskUpdatesDuringReload = useRef<Map<number, RecordingTaskDto> | null>(null)
  const pendingTaskUpdatesRef = useRef(new Map<number, RecordingTaskDto>())
  const historyDirtyRef = useRef(false)
  const recordingsDirtyRef = useRef(false)
  const [channels, reloadChannels] = usePageData(getChannels, [], '加载频道失败')
  const [profiles, reloadChannelProfiles] = usePageData(getChannelProfiles, [])
  const channelProfiles = useMemo(() => Object.fromEntries(profiles.map((result) => [result.channelId, result])), [profiles])
  const [recordings, reloadRecordings, recordingsStatus] = usePageData(getRecordings, [], '加载录制文件失败')
  const [timers, reloadTimers] = usePageData(getTimers, [], '加载定时规则失败')
  const [autoRecRules, reloadAutoRecRules] = usePageData(getAutoRecRules, [], '加载自动录制规则失败')
  const [systemStatus, setSystemStatus] = useState<SystemStatus | null>(null)
  const [appConfig, setAppConfig] = useState<AppConfig | null>(null)
  const [configLoading, setConfigLoading] = useState(true)
  const configRequestRef = useRef<Promise<void> | null>(null)
  const [taskErrorLog, setTaskErrorLog] = useState<TaskErrorLogEntry[]>([])
  const taskErrorLogGenerationRef = useRef(0)
  const [wsConnectionStatus, setWsConnectionStatus] = useState<'connecting' | 'connected' | 'reconnecting' | 'disconnected'>('connecting')
  const [browserOnline, setBrowserOnline] = useState(() => navigator.onLine)
  const [lastApiSuccessAt, setLastApiSuccessAt] = useState<number | null>(null)
  const [debouncedTotalBitrateKbps, setDebouncedTotalBitrateKbps] = useState(0)
  const bitrateDebounceTimerRef = useRef<number | undefined>(undefined)
  
  const { theme, setTheme } = useTheme()
  const themeMode = (theme === 'system' ? (window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light') : theme) as 'light' | 'dark'

  const setThemeMode = useCallback((mode: 'light' | 'dark') => {
      setTheme(mode)
  }, [setTheme])

  const serverOffsetMsRef = useRef(0)
  const notifySuccess = useCallback((text: string) => {
    toast.success(text)
  }, [])

  const notifyError = useCallback((text: string) => {
    toast.error(text)
  }, [])

  const reloadTasks = useCallback(async () => {
    const updates = new Map<number, RecordingTaskDto>()
    taskUpdatesDuringReload.current = updates
    historyDirtyRef.current = false
    try {
      const data = await getActiveTasks()
      if (taskUpdatesDuringReload.current !== updates) return

      // 快照覆盖请求前的缓冲；请求期间的推送（包括已攒批应用的）则覆盖快照。
      const merged = mergeActiveTasks(data.items, updates.values())
      pendingTaskUpdatesRef.current.clear()
      // 若途中又有任务结束，下一批会重新取总数，不能用这次快照通知历史页。
      const staleHistory = historyDirtyRef.current
      setTaskState((previous) => ({
        tasks: merged.tasks,
        historyTotal: staleHistory ? previous.historyTotal : data.historyTotal,
        scheduleRevision: previous.scheduleRevision + 1,
        taskRevision: staleHistory ? previous.taskRevision : previous.taskRevision + 1,
      }))
    } catch {
      if (taskUpdatesDuringReload.current === updates) {
        notifyError('加载任务失败')
        // 写操作可能已经成功，历史和单条查询不依赖活动任务请求成功。
        setTaskState((previous) => ({
          ...previous, taskRevision: previous.taskRevision + 1, scheduleRevision: previous.scheduleRevision + 1,
        }))
      }
    } finally {
      if (taskUpdatesDuringReload.current === updates) {
        taskUpdatesDuringReload.current = null
      }
    }
  }, [notifyError])

  const reloadConfig = useCallback(() => {
    if (configRequestRef.current) return configRequestRef.current

    setConfigLoading(true)
    const request = getConfig()
      .then((data) => {
        if (configRequestRef.current === request) setAppConfig(data)
      })
      .catch(() => {
        if (configRequestRef.current === request) notifyError('加载配置失败')
      })
      .finally(() => {
        if (configRequestRef.current !== request) return
        configRequestRef.current = null
        setConfigLoading(false)
      })
    configRequestRef.current = request
    return request
  }, [notifyError])

  const reloadTaskErrorLog = useCallback(async () => {
    try {
      const data = await getTaskErrorLog()
      const previousGeneration = taskErrorLogGenerationRef.current
      taskErrorLogGenerationRef.current = data.generation
      setTaskErrorLog((previous) => {
        // 同代次下合并快照，避免拉取期间到达的增量被覆盖；代次变化（清空）则整体替换
        if (data.generation !== previousGeneration) {
          return data.entries.slice(-CLIENT_ERROR_LOG_LIMIT)
        }
        return mergeTaskErrorEntries(previous, data.entries)
      })
    } catch {
      // 错误日志加载失败不打断主流程
    }
  }, [])

  const applyTaskErrorLogMessage = useCallback((message: TaskErrorLogMessage) => {
    if (message.reset) {
      taskErrorLogGenerationRef.current = message.generation
      setTaskErrorLog(message.entries.slice(-50_000))
      return
    }

    if (message.generation !== taskErrorLogGenerationRef.current) {
      // 代次变化说明中间可能错过清空，重新拉全量快照
      void reloadTaskErrorLog()
      return
    }

    if (message.entries.length === 0) {
      return
    }

    setTaskErrorLog((previous) => mergeTaskErrorEntries(previous, message.entries))
  }, [reloadTaskErrorLog])

  const clearTaskErrorLogAction = useCallback(async () => {
    try {
      await clearTaskErrorLogApi()
      setTaskErrorLog([])
    } catch {
      // 错误提示由 api 层统一处理
    }
  }, [])

  const refreshSystemStatus = useCallback(async () => {
    try {
      const status = await getSystemStatus()
      setLastApiSuccessAt(Date.now())
      serverOffsetMsRef.current = new Date(status.systemTime).getTime() - Date.now()
      setSystemStatus(status)
    } catch {
      notifyError('加载系统状态失败')
    }
  }, [notifyError])

  useEffect(() => {
    const timer = window.setTimeout(() => {
      refreshSystemStatus()
      reloadConfig()
    }, 0)
    return () => window.clearTimeout(timer)
  }, [refreshSystemStatus, reloadConfig])

  const reloadPageData = useCallback((onFocus: boolean) => {
    const hasRecordingForm = ['/tasks', '/epg', '/timers', '/autorec'].includes(page)
    const isPlayer = page === '/player'
    const isMulticastScan = page === '/multicast-scan'
    if (hasRecordingForm || isPlayer || isMulticastScan || ['/', '/overview', '/channels', '/channels/import'].includes(page)) {
      void reloadChannels()
    }
    // 频道页挂载和检测结束时会自行加载档案，录像页挂载时也会自行加载文件；
    // 播放器页需要频道编码/分辨率信息，挂载时一并加载档案。
    if (hasRecordingForm || ((onFocus || isPlayer) && (page === '/channels' || isPlayer))) {
      void reloadChannelProfiles()
    }
    if (isPlayer || (onFocus && page === '/recordings')) void reloadRecordings()
    if (page === '/timers') void reloadTimers()
    if (page === '/autorec' || page === '/tasks') void reloadAutoRecRules()
  }, [page, reloadChannels, reloadChannelProfiles, reloadRecordings, reloadTimers, reloadAutoRecRules])

  useEffect(() => {
    const timer = window.setTimeout(() => reloadPageData(false), 0)
    return () => window.clearTimeout(timer)
  }, [reloadPageData])

  // 每秒 tick 已移至 NowContextProvider（见渲染部分），避免本 context
  // 的 value 每秒变化把所有消费者（含 EPG 网格里数千个录制按钮）拖下水重渲染

  // 每批只同步一次终态总数和录像文件，普通进度推送不触发历史查询。
  useEffect(() => {
    const timer = window.setInterval(() => {
      const pending = pendingTaskUpdatesRef.current
      if (pending.size > 0) {
        const updates = Array.from(pending.values())
        pending.clear()
        const resyncing = historyDirtyRef.current || taskUpdatesDuringReload.current !== null
        setTaskState((previous) => {
          const merged = mergeActiveTasks(previous.tasks, updates)
          return {
            ...previous,
            tasks: merged.tasks,
            scheduleRevision: merged.scheduleChanged ? previous.scheduleRevision + 1 : previous.scheduleRevision,
            taskRevision: merged.added && !resyncing ? previous.taskRevision + 1 : previous.taskRevision,
          }
        })
      }
      if (historyDirtyRef.current) void reloadTasks()
      if (recordingsDirtyRef.current) {
        recordingsDirtyRef.current = false
        if (page === '/recordings') void reloadRecordings()
      }
    }, 200)
    return () => window.clearInterval(timer)
  }, [page, reloadTasks, reloadRecordings])

  useEffect(() => {
    const onOnline = () => setBrowserOnline(true)
    const onOffline = () => setBrowserOnline(false)
    window.addEventListener('online', onOnline)
    window.addEventListener('offline', onOffline)
    return () => {
      window.removeEventListener('online', onOnline)
      window.removeEventListener('offline', onOffline)
    }
  }, [])

  useEffect(() => {
    let timer: number | undefined
    const scheduleSync = () => {
      window.clearTimeout(timer)
      if (document.visibilityState !== 'visible') return
      timer = window.setTimeout(() => {
        refreshSystemStatus()
        reloadTasks()
        reloadConfig()
        reloadPageData(true)
      }, 150)
    }
    document.addEventListener('visibilitychange', scheduleSync)
    window.addEventListener('focus', scheduleSync)
    return () => {
      window.clearTimeout(timer)
      document.removeEventListener('visibilitychange', scheduleSync)
      window.removeEventListener('focus', scheduleSync)
    }
  }, [refreshSystemStatus, reloadTasks, reloadConfig, reloadPageData])

  useEffect(() => {
    let cancelled = false

    const ping = async () => {
      try {
        const status = await getSystemStatus()
        if (cancelled) return
        setLastApiSuccessAt(Date.now())
        serverOffsetMsRef.current = new Date(status.systemTime).getTime() - Date.now()
        setSystemStatus(status)
      } catch {
        return
      }
    }

    const timer = window.setInterval(ping, 15000)
    return () => {
      cancelled = true
      window.clearInterval(timer)
    }
  }, [])

  useEffect(() => {
    const syncTasks = () => {
      void reloadTasks()
      void reloadTaskErrorLog()
    }
    // 优先在推送通道就绪后取初始快照；连接慢或不可用时不阻塞首屏。
    const fallback = window.setTimeout(syncTasks, 250)
    const disconnect = connectWebSocket({
      onTaskUpdate: (task) => {
        taskUpdatesDuringReload.current?.set(task.id, task)
        pendingTaskUpdatesRef.current.set(task.id, task)
        if (!isActiveTask(task)) {
          historyDirtyRef.current = true
          recordingsDirtyRef.current = true
        }
      },
      onSystemStatus: (status) => {
        serverOffsetMsRef.current = new Date(status.systemTime).getTime() - Date.now()
        setSystemStatus(status)
      },
      onTaskErrorLog: applyTaskErrorLogMessage,
      onConnectionStatus: (status) => {
        setWsConnectionStatus(status)
        if (status === 'connected') {
          window.clearTimeout(fallback)
          syncTasks()
        }
      },
    })
    return () => {
      window.clearTimeout(fallback)
      disconnect()
    }
  }, [applyTaskErrorLogMessage, reloadTasks, reloadTaskErrorLog])

  const createTaskAction = useCallback(
    async (payload: CreateTaskPayload) => {
      try {
        const task = await createTask(payload)
        if (normalizeStatus(task.status) === 'Failed') {
          const error = task.errorMessage?.trim()
          notifyError(`任务 #${task.id} 已创建但已失败，请查看历史任务${error ? `：${error}` : ''}`)
        } else {
          notifySuccess('任务已创建')
        }
        void reloadTasks()
        // HTTP 成功时任务记录已创建，即使状态为 Failed 也不应当作请求失败。
        return true
      } catch (error) {
        if (payload.expectedChannelSourceKey && error instanceof ApiRequestError && error.status === 409) {
          void reloadChannels()
        }
        return false
      }
    },
    [notifyError, notifySuccess, reloadTasks, reloadChannels],
  )

  const removeActiveTasks = useCallback((ids: number[]) => {
    if (ids.length === 0) return
    const removed = new Set(ids)
    for (const id of removed) pendingTaskUpdatesRef.current.delete(id)
    setTaskState((previous) => ({
      ...previous,
      tasks: previous.tasks.filter((task) => !removed.has(task.id)),
      scheduleRevision: previous.scheduleRevision + 1,
    }))
  }, [])

  const stopTaskAction = useCallback(
    async (id: number) => {
      try {
        await stopTask(id)
        removeActiveTasks([id])
        notifySuccess('已发送停止请求')
        reloadTasks()
      } catch {
        return
      }
    },
    [notifySuccess, reloadTasks, removeActiveTasks],
  )

  const stopTasksAction = useCallback(
    async (ids: number[]) => {
      if (ids.length === 0) return

      try {
        const result = await stopTasksApi(ids)
        removeActiveTasks(result.succeededIds)
        if (result.failed === 0) {
          notifySuccess(`已发送 ${result.succeeded} 个停止请求`)
        } else if (result.succeeded > 0) {
          notifyError(`已发送 ${result.succeeded} 个停止请求，${result.failed} 个失败`)
        } else {
          notifyError('批量停止失败')
        }
      } catch {
        notifyError('批量停止失败')
      } finally {
        reloadTasks()
      }
    },
    [notifyError, notifySuccess, reloadTasks, removeActiveTasks],
  )

  const updateTaskEndTimeAction = useCallback(
    async (id: number, payload: UpdateTaskEndTimePayload) => {
      try {
        const updated = await updateTaskEndTimeApi(id, payload)
        void reloadTasks()
        notifySuccess(updated.autoRecRuleId != null ? '结束时间已更新，之后不再跟随节目表' : '结束时间已更新')
        return 'saved' as const
      } catch (error) {
        if (error instanceof ApiRequestError && error.status === 409) {
          await reloadTasks()
          return 'conflict' as const
        }
        return 'failed' as const
      }
    },
    [notifySuccess, reloadTasks],
  )

  const updateTaskTimeAction = useCallback(
    async (id: number, payload: UpdateTaskTimePayload) => {
      try {
        const updated = await updateTaskTimeApi(id, payload)
        void reloadTasks()
        const changedTime = payload.startTime !== undefined || payload.endTime !== undefined
        notifySuccess(changedTime && updated.autoRecRuleId != null
          ? '任务信息已更新，之后不再跟随节目表'
          : '任务信息已更新')
        return 'saved' as const
      } catch (error) {
        if (error instanceof ApiRequestError && error.status === 409) {
          await reloadTasks()
          return 'conflict' as const
        }
        return 'failed' as const
      }
    },
    [notifySuccess, reloadTasks],
  )

  const followAutoRecTaskAction = useCallback(
    async (id: number) => {
      try {
        await followAutoRecTaskApi(id)
        notifySuccess('已恢复跟随节目表')
        reloadTasks()
        return true
      } catch {
        return false
      }
    },
    [notifySuccess, reloadTasks],
  )

  const deleteTaskAction = useCallback(
    async (id: number) => {
      try {
        await deleteTask(id)
        removeActiveTasks([id])
        notifySuccess('已删除任务')
        void reloadTasks()
        return true
      } catch {
        return false
      }
    },
    [notifySuccess, reloadTasks, removeActiveTasks],
  )

  const deleteTasksAction = useCallback(
    async (ids: number[]) => {
      if (ids.length === 0) return

      try {
        const result = await deleteTasksApi(ids)
        removeActiveTasks(result.succeededIds)
        if (result.failed === 0) {
          notifySuccess(`已删除 ${result.succeeded} 条任务记录`)
        } else if (result.succeeded > 0) {
          notifyError(`已删除 ${result.succeeded} 条记录，${result.failed} 条失败`)
        } else {
          notifyError('批量删除失败')
        }
      } catch {
        notifyError('批量删除失败')
      } finally {
        reloadTasks()
      }
    },
    [notifyError, notifySuccess, reloadTasks, removeActiveTasks],
  )

  const deleteRecordingsAction = useCallback(
    async (fileNames: string[]): Promise<RecordingFileDeleteResult | null> => {
      if (fileNames.length === 0) return null

      try {
        const result = await deleteRecordingsApi(fileNames)
        if (result.failed === 0) {
          notifySuccess(`已删除 ${result.succeeded} 个录像文件`)
        } else if (result.succeeded > 0) {
          notifyError(`已删除 ${result.succeeded} 个，${result.failed} 个失败`)
        } else {
          notifyError(result.failedItems[0]?.reason ? `删除失败：${result.failedItems[0].reason}` : '删除失败')
        }
        return result
      } catch {
        return null
      } finally {
        reloadRecordings()
      }
    },
    [notifyError, notifySuccess, reloadRecordings],
  )

  const addChannelAction = useCallback(
    async (payload: { name: string; url: string; group?: string | null }) => {
      try {
        await addChannel(payload)
        notifySuccess('已添加频道')
        void reloadChannels()
        return true
      } catch {
        return false
      }
    },
    [notifySuccess, reloadChannels],
  )

  const updateChannelAction = useCallback(
    async (payload: ChannelConfig) => {
      try {
        await updateChannel(payload.id, payload)
        notifySuccess('已保存')
        void reloadChannels()
        void reloadChannelProfiles()
        return true
      } catch {
        return false
      }
    },
    [notifySuccess, reloadChannels, reloadChannelProfiles],
  )

  const deleteChannelAction = useCallback(
    async (id: number) => {
      try {
        await removeChannel(id)
        notifySuccess('已删除频道')
        reloadChannels()
        reloadChannelProfiles()
      } catch {
        return
      }
    },
    [notifySuccess, reloadChannels, reloadChannelProfiles],
  )

  const createTimerAction = useCallback(
    async (payload: TimerUpsertPayload) => {
      try {
        await createTimerApi(payload)
        notifySuccess('定时规则已创建')
        reloadTimers()
      } catch {
        return
      }
    },
    [notifySuccess, reloadTimers],
  )

  const updateTimerAction = useCallback(
    async (id: number, payload: TimerUpsertPayload) => {
      try {
        await updateTimerApi(id, payload)
        notifySuccess('定时规则已保存')
        reloadTimers()
        // 规则更新/删除会级联清理预生成的待录任务，任务列表需要同步
        reloadTasks()
      } catch {
        return
      }
    },
    [notifySuccess, reloadTimers, reloadTasks],
  )

  const deleteTimerAction = useCallback(
    async (id: number) => {
      try {
        await deleteTimerApi(id)
        notifySuccess('已删除定时规则')
        reloadTimers()
        reloadTasks()
      } catch {
        return
      }
    },
    [notifySuccess, reloadTimers, reloadTasks],
  )

  const createAutoRecRuleAction = useCallback(
    async (payload: AutoRecUpsertPayload) => {
      try {
        await createAutoRecRuleApi(payload)
        notifySuccess('自动录制规则已创建')
        reloadAutoRecRules()
        reloadTasks()
      } catch {
        return
      }
    },
    [notifySuccess, reloadAutoRecRules, reloadTasks],
  )

  const updateAutoRecRuleAction = useCallback(
    async (id: number, payload: AutoRecUpsertPayload) => {
      try {
        await updateAutoRecRuleApi(id, payload)
        notifySuccess('自动录制规则已保存')
        reloadAutoRecRules()
        reloadTasks()
      } catch {
        return
      }
    },
    [notifySuccess, reloadAutoRecRules, reloadTasks],
  )

  const deleteAutoRecRuleAction = useCallback(
    async (id: number) => {
      try {
        await deleteAutoRecRuleApi(id)
        notifySuccess('已删除自动录制规则')
        reloadAutoRecRules()
        reloadTasks()
      } catch {
        return
      }
    },
    [notifySuccess, reloadAutoRecRules, reloadTasks],
  )

  const syncAutoRecRulesAction = useCallback(
    async () => {
      try {
        await syncAutoRecRulesApi()
        notifySuccess('自动录制已同步')
        reloadAutoRecRules()
        reloadTasks()
      } catch {
        return
      }
    },
    [notifySuccess, reloadAutoRecRules, reloadTasks],
  )

  const updateConfigAction = useCallback(async (payload: UpdateConfigPayload) => {
    const data = await updateConfig(payload)
    // 保存前发起的刷新可能晚于保存响应返回，不能用旧快照覆盖新配置。
    configRequestRef.current = null
    setConfigLoading(false)
    setAppConfig(data)
    notifySuccess('保存成功')
    return data
  }, [notifySuccess])

  // 计算实时总码率
  const totalBitrateKbps = useMemo(() => {
    return tasks
      .filter(task => normalizeStatus(task.status) === 'Recording')
      .reduce((total, task) => total + getRecordingBitrateKbps(task, Date.now()), 0)
  }, [tasks])

  // 防抖处理实时码率，避免频繁变化
  useEffect(() => {
    if (bitrateDebounceTimerRef.current) {
      window.clearTimeout(bitrateDebounceTimerRef.current)
    }
    
    bitrateDebounceTimerRef.current = window.setTimeout(() => {
      setDebouncedTotalBitrateKbps(totalBitrateKbps)
    }, 300) // 300ms防抖
    
    return () => {
      if (bitrateDebounceTimerRef.current) {
        window.clearTimeout(bitrateDebounceTimerRef.current)
      }
    }
  }, [totalBitrateKbps])

  const value = useMemo<AppContextValue>(
    () => ({
      tasks,
      historyTotal,
      taskRevision,
      scheduleRevision,
      channels,
      channelProfiles,
      recordings,
      recordingsStatus,
      timers,
      autoRecRules,
      systemStatus,
      appConfig,
      configLoading,
      taskErrorLog,
      wsConnectionStatus,
      browserOnline,
      lastApiSuccessAt,
      themeMode,
      setThemeMode,
      reloadTasks,
      reloadChannels,
      reloadChannelProfiles,
      reloadRecordings,
      reloadTimers,
      reloadAutoRecRules,
      reloadConfig,
      createTask: createTaskAction,
      stopTask: stopTaskAction,
      stopTasks: stopTasksAction,
      updateTaskEndTime: updateTaskEndTimeAction,
      updateTaskTime: updateTaskTimeAction,
      followAutoRecTask: followAutoRecTaskAction,
      deleteTask: deleteTaskAction,
      deleteTasks: deleteTasksAction,
      deleteRecordings: deleteRecordingsAction,
      clearTaskErrorLog: clearTaskErrorLogAction,
      addChannel: addChannelAction,
      updateChannel: updateChannelAction,
      deleteChannel: deleteChannelAction,
      createTimer: createTimerAction,
      updateTimer: updateTimerAction,
      deleteTimer: deleteTimerAction,
      createAutoRecRule: createAutoRecRuleAction,
      updateAutoRecRule: updateAutoRecRuleAction,
      deleteAutoRecRule: deleteAutoRecRuleAction,
      syncAutoRecRules: syncAutoRecRulesAction,
      updateConfig: updateConfigAction,
      getTaskMediaInfo,
      getRecordingMediaInfo,
      totalBitrateKbps: debouncedTotalBitrateKbps,
    }),
    [
      tasks,
      historyTotal,
      taskRevision,
      scheduleRevision,
      channels,
      channelProfiles,
      recordings,
      recordingsStatus,
      timers,
      autoRecRules,
      systemStatus,
      appConfig,
      configLoading,
      taskErrorLog,
      wsConnectionStatus,
      browserOnline,
      lastApiSuccessAt,
      themeMode,
      setThemeMode,
      reloadTasks,
      reloadChannels,
      reloadChannelProfiles,
      reloadRecordings,
      reloadTimers,
      reloadAutoRecRules,
      reloadConfig,
      createTaskAction,
      stopTaskAction,
      stopTasksAction,
      updateTaskEndTimeAction,
      updateTaskTimeAction,
      followAutoRecTaskAction,
      deleteTaskAction,
      deleteTasksAction,
      deleteRecordingsAction,
      clearTaskErrorLogAction,
      addChannelAction,
      updateChannelAction,
      deleteChannelAction,
      createTimerAction,
      updateTimerAction,
      deleteTimerAction,
      createAutoRecRuleAction,
      updateAutoRecRuleAction,
      deleteAutoRecRuleAction,
      syncAutoRecRulesAction,
      updateConfigAction,
      debouncedTotalBitrateKbps,
    ],
  )

  // NowProvider 独立提供每秒 tick：它自身重渲染不会波及本 context 的消费者
  return (
    <AppContext.Provider value={value}>
      <NowContextProvider serverOffsetRef={serverOffsetMsRef}>{children}</NowContextProvider>
    </AppContext.Provider>
  )
}
