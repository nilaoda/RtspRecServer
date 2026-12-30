import { toast } from 'sonner'
import type {
  AppConfig,
  AutoRecRule,
  AutoRecUpsertPayload,
  BulkTaskResult,
  ChannelBulkEditItem,
  ChannelBulkEditResult,
  ChannelBulkResult,
  ChannelConfig,
  ChannelDiagnosticsSnapshot,
  ChannelProbeResult,
  ConflictPreview,
  ConflictPreviewRequest,
  CreateTaskPayload,
  LogFileContent,
  LogFileInfo,
  MulticastScanInterface,
  MulticastScanRequest,
  MulticastScanSnapshot,
  RecordingFileInfo,
  RecordingFileDeleteResult,
  RecordingSourceBitrate,
  RecordingTaskDto,
  RecordingTaskRuntimeSnapshot,
  RecordingTimer,
  SystemStatus,
  TaskErrorLogSnapshot,
  TimerUpsertPayload,
  UpdateTaskEndTimePayload,
  UpdateTaskTimePayload,
} from '../types'
import type {
  EpgChannel,
  BackendEpgProgram,
  BackendCurrentProgramInfo,
  EpgChannelWithPrograms,
} from '../features/epg/types/epg'

type FetchOptions = RequestInit & { silent?: boolean }

export class ApiRequestError extends Error {
  readonly status: number

  constructor(message: string, status: number) {
    super(message)
    this.status = status
    this.name = 'ApiRequestError'
  }
}

let lastToastAt = 0

const notifyError = (text: string, options?: FetchOptions) => {
  if (options?.silent) {
    return
  }
  const now = Date.now()
  if (now - lastToastAt < 2000) {
    return
  }
  lastToastAt = now
  toast.error(text)
}

const readErrorMessage = async (response: Response) => {
  let errorText = `请求失败: ${response.status}`
  try {
    const contentType = response.headers.get('content-type') ?? ''
    if (contentType.includes('application/json')) {
      const data = (await response.json()) as {
        message?: string
        detail?: string
        title?: string
        error?: string
      }
      const candidate =
        (typeof data?.message === 'string' && data.message.trim()) ||
        (typeof data?.detail === 'string' && data.detail.trim()) ||
        (typeof data?.title === 'string' && data.title.trim()) ||
        (typeof data?.error === 'string' && data.error.trim())
      if (candidate) {
        errorText = candidate
      }
    } else {
      const text = await response.text()
      if (text.trim()) {
        errorText = text
      }
    }
  } catch {
    return errorText
  }
  return errorText
}

const fetchJson = async <T>(url: string, options?: FetchOptions) => {
  let response: Response
  try {
    response = await fetch(url, options)
  } catch (err) {
    const aborted = options?.signal?.aborted || (err instanceof DOMException && err.name === 'AbortError')
    if (!aborted) {
      notifyError(`请求失败: ${err instanceof Error ? err.message : '网络错误'}`, options)
    }
    throw err
  }
  if (!response.ok) {
    const errorText = await readErrorMessage(response)
    notifyError(errorText, options)
    throw new ApiRequestError(errorText, response.status)
  }
  if (response.status === 204) {
    return undefined as T
  }
  const text = await response.text()
  if (!text.trim()) {
    return undefined as T
  }
  return JSON.parse(text) as T
}

export const signPlaybackLinks = (paths: string[]) =>
  fetchJson<string[]>('/api/playback-links', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(paths),
  })

export const getSystemStatus = () => fetchJson<SystemStatus>('/api/system/status', { silent: true })

export const getActiveTasks = () =>
  fetchJson<{ items: RecordingTaskDto[]; historyTotal: number }>('/api/tasks/active', { silent: true })

export const getTask = (id: string, signal: AbortSignal) =>
  fetchJson<RecordingTaskDto>(`/api/tasks/${encodeURIComponent(id)}`, { silent: true, signal })

export type RecordingFailureSummary = {
  total: number
  items: { task: RecordingTaskDto; failureCount: number; activeRetry?: RecordingTaskDto | null }[]
}

export const getFailureSummary = (signal: AbortSignal) =>
  fetchJson<RecordingFailureSummary>('/api/tasks/failure-summary', { silent: true, cache: 'no-store', signal })

export const getTaskHistory = (query: URLSearchParams, signal: AbortSignal) =>
  fetchJson<{ items: RecordingTaskDto[]; total: number; page: number }>(`/api/tasks/history?${query}`, { silent: true, signal })

export const getSourceBitrates = (signal: AbortSignal) =>
  fetchJson<RecordingSourceBitrate[]>('/api/tasks/source-bitrates', { silent: true, cache: 'no-store', signal })

export const getTaskRuntime = (signal: AbortSignal) =>
  fetchJson<RecordingTaskRuntimeSnapshot>('/api/tasks/runtime', { silent: true, cache: 'no-store', signal })

export const previewTaskConflicts = (request: ConflictPreviewRequest, signal: AbortSignal) =>
  fetchJson<ConflictPreview>('/api/tasks/conflicts/preview', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
    silent: true,
    signal,
  })

export const getTaskErrorLog = () => fetchJson<TaskErrorLogSnapshot>('/api/task-errors', { silent: true })

export const clearTaskErrorLog = () =>
  fetchJson<{ message: string }>('/api/task-errors', { method: 'DELETE' })

export const createTask = (payload: CreateTaskPayload) =>
  fetchJson<RecordingTaskDto>('/api/tasks', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const createTasks = (drafts: CreateTaskPayload[]) =>
  fetchJson<ChannelBulkEditResult>('/api/tasks/bulk-create', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(drafts),
  })

export const stopTask = (id: number) =>
  fetchJson<{ message: string }>(`/api/tasks/${id}/stop`, { method: 'POST' })

export const retryTask = (id: number) =>
  fetchJson<RecordingTaskDto>(`/api/tasks/${id}/retry`, { method: 'POST' })

export const cancelTaskRetry = (id: number) =>
  fetchJson<RecordingTaskDto>(`/api/tasks/${id}/cancel-retry`, { method: 'POST' })

export const skipTimerTask = (id: number) =>
  fetchJson<RecordingTaskDto>(`/api/tasks/${id}/skip-once`, { method: 'POST' })

export const stopTasks = (ids: number[]) =>
  fetchJson<BulkTaskResult>('/api/tasks/bulk-stop', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ taskIds: ids }),
  })

export const extendLiveTasks = (taskIds: number[], minutes: number) =>
  fetchJson<BulkTaskResult>('/api/tasks/bulk-extend', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ taskIds, minutes }),
  })

export const updateTasksEndTime = (taskIds: number[], endTime: string) =>
  fetchJson<BulkTaskResult>('/api/tasks/bulk-end-time', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ taskIds, endTime }),
  })

export const updateTaskEndTime = (id: number, payload: UpdateTaskEndTimePayload) =>
  fetchJson<RecordingTaskDto>(`/api/tasks/${id}/end-time`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const updateTaskTime = (id: number, payload: UpdateTaskTimePayload) =>
  fetchJson<RecordingTaskDto>(`/api/tasks/${id}/time`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const followAutoRecTask = (id: number) =>
  fetchJson<RecordingTaskDto>(`/api/tasks/${id}/auto-rec/follow`, { method: 'POST' })

export const deleteTask = (id: number) =>
  fetchJson<{ message: string }>(`/api/tasks/${id}`, { method: 'DELETE' })

export const deleteTasks = (ids: number[]) =>
  fetchJson<BulkTaskResult>('/api/tasks/bulk-delete', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ taskIds: ids }),
  })

export const getTaskMediaInfo = async (id: number, options?: Pick<FetchOptions, 'signal' | 'silent'>) => {
  const data = await fetchJson<{ content?: string }>(`/api/tasks/${id}/mediainfo`, options)
  return data?.content ?? ''
}

export const getTaskLog = (id: number, signal?: AbortSignal) =>
  fetchJson<LogFileContent>(`/api/tasks/${id}/log`, { silent: true, signal })

// ---- 定时录制规则 ----

export const getTimers = () => fetchJson<RecordingTimer[]>('/api/timers', { silent: true })

export const createTimer = (payload: TimerUpsertPayload) =>
  fetchJson<RecordingTimer>('/api/timers', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const updateTimer = (id: number, payload: TimerUpsertPayload) =>
  fetchJson<RecordingTimer>(`/api/timers/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const deleteTimer = (id: number) =>
  fetchJson<{ message: string }>(`/api/timers/${id}`, { method: 'DELETE' })

// ---- EPG 自动录制规则 ----

export const getAutoRecRules = () => fetchJson<AutoRecRule[]>('/api/autorec', { silent: true })

export const createAutoRecRule = (payload: AutoRecUpsertPayload) =>
  fetchJson<AutoRecRule>('/api/autorec', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const updateAutoRecRule = (id: number, payload: AutoRecUpsertPayload) =>
  fetchJson<AutoRecRule>(`/api/autorec/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const deleteAutoRecRule = (id: number) =>
  fetchJson<{ message: string }>(`/api/autorec/${id}`, { method: 'DELETE' })

export const syncAutoRecRules = () =>
  fetchJson<{ message: string }>('/api/autorec/sync', { method: 'POST' })

export const getChannels = () => fetchJson<ChannelConfig[]>('/api/channels', { silent: true })

export const getMulticastScanInterfaces = () =>
  fetchJson<MulticastScanInterface[]>('/api/multicast-scan/interfaces', { silent: true })

export const getMulticastScanStatus = (signal?: AbortSignal) =>
  fetchJson<MulticastScanSnapshot>('/api/multicast-scan/status', { silent: true, cache: 'no-store', signal })

export const startMulticastScan = (payload: MulticastScanRequest) =>
  fetchJson<MulticastScanSnapshot>('/api/multicast-scan/start', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const stopMulticastScan = () =>
  fetchJson<MulticastScanSnapshot>('/api/multicast-scan/stop', { method: 'POST' })

export const addChannel = (payload: { name: string; url: string; group?: string | null }) =>
  fetchJson<ChannelConfig>('/api/channels', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const getChannelProfiles = () => fetchJson<ChannelProbeResult[]>('/api/channels/profiles', { silent: true })

export const getChannelDiagnostics = (probeRevision: string, signal: AbortSignal) =>
  fetchJson<ChannelDiagnosticsSnapshot>(`/api/channels/diagnostics?probeRevision=${encodeURIComponent(probeRevision)}`, {
    signal, cache: 'no-store', silent: true,
  })

export const startChannelRecordingSimulation = (channelId: number, durationSeconds: number) =>
  fetchJson<void>(`/api/channels/${channelId}/simulate-recording?durationSeconds=${durationSeconds}`, { method: 'POST' })

export const stopChannelRecordingSimulation = (channelId: number, runId: string) =>
  fetchJson<void>(`/api/channels/${channelId}/simulate-recording/${runId}`, { method: 'DELETE' })

export const startChannelScan = (
  channelIds: number[],
  concurrency: number,
  retries: number,
) =>
  fetchJson<void>('/api/channels/scan', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ channelIds, concurrency, retries }),
  })

export const stopChannelScan = (scanId: string) =>
  fetchJson<void>(`/api/channels/scan/${scanId}`, { method: 'DELETE' })

export const importChannels = (channels: { name: string; url: string; group?: string | null }[]) =>
  fetchJson<{ addedCount: number; channels: ChannelConfig[] }>('/api/channels/import', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ channels }),
    silent: true,
  })

export const updateChannel = (id: number, payload: ChannelConfig) =>
  fetchJson<ChannelConfig>(`/api/channels/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export const removeChannel = (id: number) =>
  fetchJson<{ message: string }>(`/api/channels/${id}`, { method: 'DELETE' })

export const deleteChannels = (channelIds: number[]) =>
  fetchJson<ChannelBulkResult>('/api/channels/bulk-delete', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ channelIds }),
  })

export const bulkEditChannels = (channels: ChannelBulkEditItem[]) =>
  fetchJson<ChannelBulkEditResult>('/api/channels/bulk-edit', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ channels }),
  })

export const getRecordings = () => fetchJson<RecordingFileInfo[]>('/api/recordings', { silent: true })

export const getRecordingDuration = (fileName: string) =>
  fetchJson<{ durationSeconds?: number | null }>(`/api/recordings/duration/${encodeURIComponent(fileName)}`, { silent: true })

export const setRecordingProtection = (fileName: string, isProtected: boolean) =>
  fetchJson<void>('/api/recordings/protection', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ fileName, isProtected }),
  })

export const deleteRecordings = (fileNames: string[]) =>
  fetchJson<RecordingFileDeleteResult>('/api/recordings/bulk-delete', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ fileNames }),
  })

export const getRecordingMediaInfo = (filePath: string) =>
  fetchJson<{ content?: string }>(`/api/recordings/mediainfo?filePath=${encodeURIComponent(filePath)}`)
    .then((data) => data?.content ?? '')

export const getLogs = () => fetchJson<LogFileInfo[]>('/api/logs', { silent: true })

export const getLogContent = (fileName: string, signal?: AbortSignal) =>
  fetchJson<LogFileContent>(`/api/logs/${encodeURIComponent(fileName)}`, { silent: true, cache: 'no-store', signal })

export const getConfig = () => fetchJson<AppConfig>('/api/config', { silent: true })

export type UpdateConfigPayload = {
  siteName?: string
  timeZone?: string
  huaweiTimeOffsetHours?: number
  zteTimeOffsetHours?: number
  port?: number
  recordPath?: string
  host?: string[]
  https?: {
    enabled?: boolean
    port?: number
  }
  useAuth?: boolean
  username?: string
  password?: string | null
  maxRecordingTasks?: number
  maxRecordingWriters?: number
  maxAutoRetries?: number
  hlsPlaybackConcurrency?: number
  recordingTransport?: AppConfig['recordingTransport']
  allowRtspPlaybackExtension?: boolean
  preferRtspLiveRecording?: boolean
  writeRecordingLog?: boolean
  taskErrorLogMaxEntries?: number
  epg?: {
    url?: string
    updateTime?: string
    refreshIntervalHours?: number
    cacheDurationHours?: number
  }
}

export const updateConfig = (payload: UpdateConfigPayload) =>
  fetchJson<AppConfig>('/api/config', {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })

export type McpTokenScope = 'read' | 'control'

export type McpTokenResponse = {
  token: string
  scope: McpTokenScope
  expiresAt?: string | null
}

export const createMcpToken = (scope: McpTokenScope, expiresInDays: number) =>
  fetchJson<McpTokenResponse>('/api/mcp/token', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ scope, expiresInDays }),
  })

export const resetMcpSigningKey = () =>
  fetchJson<{ message: string }>('/api/mcp/token/reset', { method: 'POST' })

// EPG API
export const getEpgChannels = () => fetchJson<EpgChannel[]>('/api/epg/channels', { silent: true })

export const getEpgChannelPrograms = (channelId: string) => 
  fetchJson<BackendEpgProgram[]>(`/api/epg/channels/${channelId}/programs`, { silent: true })

export const getEpgAllPrograms = (signal: AbortSignal) =>
  fetchJson<EpgChannelWithPrograms[]>('/api/epg/programs', { silent: true, cache: 'no-store', signal })

export const getEpgCurrentPrograms = () => fetchJson<BackendCurrentProgramInfo[]>(`/api/epg/current?t=${Date.now()}`, { silent: true })

export const getEpgCategories = () => fetchJson<string[]>('/api/epg/categories', { silent: true })

export const getEpgCategoryChannels = (category: string) => 
  fetchJson<EpgChannel[]>(`/api/epg/categories/${category}/channels`, { silent: true })

export const refreshEpgData = () => fetchJson<{ message: string }>('/api/epg/refresh', { method: 'POST' })
