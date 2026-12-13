import { createContext, useContext } from 'react'
import type {
  AppConfig,
  AutoRecRule,
  AutoRecUpsertPayload,
  ChannelConfig,
  ChannelProbeResult,
  CreateTaskPayload,
  RecordingFileDeleteResult,
  RecordingFileInfo,
  RecordingTaskDto,
  RecordingTimer,
  SystemStatus,
  TaskErrorLogEntry,
  TimerUpsertPayload,
  UpdateTaskEndTimePayload,
  UpdateTaskTimePayload,
} from '../types'
import type { UpdateConfigPayload } from '../services/api'

export type ConnectionStatus = 'connecting' | 'connected' | 'reconnecting' | 'disconnected'
export type TaskEditResult = 'saved' | 'conflict' | 'failed'

export type AppContextValue = {
  tasks: RecordingTaskDto[] // 仅待录和录制中的任务
  historyTotal: number
  taskRevision: number // 历史列表及单任务深链的刷新依据，不随录制进度变化
  scheduleRevision: number // 活动任务时间或状态变化时刷新并发预判
  channels: ChannelConfig[]
  channelProfiles: Record<number, ChannelProbeResult>
  recordings: RecordingFileInfo[]
  recordingsStatus: 'loading' | 'ready' | 'error'
  timers: RecordingTimer[]
  autoRecRules: AutoRecRule[]
  systemStatus: SystemStatus | null
  appConfig: AppConfig | null
  configLoading: boolean
  taskErrorLog: TaskErrorLogEntry[]
  wsConnectionStatus: ConnectionStatus
  browserOnline: boolean
  lastApiSuccessAt: number | null
  themeMode: 'dark' | 'light'
  setThemeMode: (mode: 'dark' | 'light') => void
  reloadTasks: () => Promise<void>
  reloadChannels: () => Promise<void>
  reloadChannelProfiles: () => Promise<void>
  reloadRecordings: () => Promise<void>
  reloadTimers: () => Promise<void>
  reloadAutoRecRules: () => Promise<void>
  reloadConfig: () => Promise<void>
  createTask: (payload: CreateTaskPayload) => Promise<boolean>
  stopTask: (id: number) => Promise<void>
  stopTasks: (ids: number[]) => Promise<void>
  updateTaskEndTime: (id: number, payload: UpdateTaskEndTimePayload) => Promise<TaskEditResult>
  updateTaskTime: (id: number, payload: UpdateTaskTimePayload) => Promise<TaskEditResult>
  followAutoRecTask: (id: number) => Promise<boolean>
  deleteTask: (id: number) => Promise<boolean>
  deleteTasks: (ids: number[]) => Promise<void>
  deleteRecordings: (fileNames: string[]) => Promise<RecordingFileDeleteResult | null>
  clearTaskErrorLog: () => Promise<void>
  addChannel: (payload: { name: string; url: string; group?: string | null }) => Promise<boolean>
  updateChannel: (payload: ChannelConfig) => Promise<boolean>
  deleteChannel: (id: number) => Promise<void>
  createTimer: (payload: TimerUpsertPayload) => Promise<void>
  updateTimer: (id: number, payload: TimerUpsertPayload) => Promise<void>
  deleteTimer: (id: number) => Promise<void>
  createAutoRecRule: (payload: AutoRecUpsertPayload) => Promise<void>
  updateAutoRecRule: (id: number, payload: AutoRecUpsertPayload) => Promise<void>
  deleteAutoRecRule: (id: number) => Promise<void>
  syncAutoRecRules: () => Promise<void>
  updateConfig: (payload: UpdateConfigPayload) => Promise<AppConfig>
  getTaskMediaInfo: (id: number) => Promise<string>
  getRecordingMediaInfo: (filePath: string) => Promise<string>
  totalBitrateKbps: number // 实时总码率
}

// 连接状态展示的统一判定：WS 已连接视为正常；WS 未就绪时若 30 秒内
// 有成功的 REST 请求则认为仍在连接中。nowMs 由调用方传入（useNow），
// 本函数保持纯函数以便复用。
export const resolveConnectionStatus = (
  { wsConnectionStatus, browserOnline, lastApiSuccessAt }: {
    wsConnectionStatus: ConnectionStatus
    browserOnline: boolean
    lastApiSuccessAt: number | null
  },
  nowMs: number,
): ConnectionStatus => {
  if (!browserOnline) return 'disconnected'
  if (wsConnectionStatus === 'connected') return 'connected'
  const apiRecentlyOk = lastApiSuccessAt !== null && nowMs - lastApiSuccessAt < 30000
  if (apiRecentlyOk) {
    return wsConnectionStatus === 'connecting' ? 'connecting' : 'reconnecting'
  }
  return wsConnectionStatus === 'connecting' ? 'connecting' : 'disconnected'
}

export const AppContext = createContext<AppContextValue | null>(null)

export const useAppContext = () => {
  const context = useContext(AppContext)
  if (!context) {
    throw new Error('AppContext not initialized')
  }
  return context
}
