export type PageKey = 'tasks' | 'channels' | 'recordings' | 'settings'

export type EpgConfig = {
  url: string
  updateTime: string
  refreshIntervalHours: number
  cacheDurationHours: number
}

export type HttpsConfig = {
  enabled: boolean
  port: number
}

export type AppConfig = {
  siteName: string
  timeZone: string
  huaweiTimeOffsetHours: number
  zteTimeOffsetHours: number
  port: number
  recordPath: string
  host: string[]
  https: HttpsConfig
  useAuth: boolean
  username: string
  hasPassword: boolean
  hasMcpSigningKey?: boolean
  maxRecordingTasks: number
  maxRecordingWriters: number
  maxAutoRetries: number
  hlsPlaybackConcurrency: number
  recordingTransport: 'MP2T/TCP' | 'MP2T/RTP/TCP'
  allowRtspPlaybackExtension: boolean
  preferRtspLiveRecording: boolean
  writeRecordingLog: boolean
  taskErrorLogMaxEntries: number
  epg: EpgConfig
  restartRequiredFields: string[]
}

export type RecordingStatus = 'Pending' | 'Recording' | 'Completed' | 'Failed' | 'Stopped' | 0 | 1 | 2 | 3 | 4

export type TsStreamTrack = {
  pid: number
  label: string
}

export type TsCheckAnomalyEvent = {
  timeSeconds?: number | null
  isRelativeTime?: boolean
  isEstimatedTime?: boolean
  text: string
}

export type TsCheckSummary = {
  verdict: 'pass' | 'warning' | 'error' | 'incomplete' | 'unknown'
  errorCount: number
  warningCount: number
  continuityErrors?: number | null
  transportErrors?: number | null
  udpReception?: {
    rtpMissingPackets: number | null
    startupRtpMissingPackets?: number | null
    fecRecoveredPackets: number | null
    kernelDrops: number | null
  } | null
  upstreamSignal?: {
    count: number
    timeSeconds: number
    durationMs: number
    nullPackets: number
  } | null
  // 启动预热阶段的连续计数缺口（组播加入/接收预热），不计入错误统计
  startupContinuityGaps?: number
  // 启动预热阶段被忽略的错误/警告总数（包含连续计数缺口）
  startupAnomalies?: number
  packetCount: number
  bytesScanned: number
  bitrateKbps: number
  videoBitrateKbps?: number | null
  audioBitrateKbps?: number | null
  video?: string
  audio?: string
  videoTracks?: TsStreamTrack[]
  audioTracks?: TsStreamTrack[]
  pidCount: number
  lastEvent?: string
  lastEventDetails?: TsCheckAnomalyEvent | null
  dataStartedAt?: string | null
  anomalyEvents?: string[]
  anomalyEventDetails?: TsCheckAnomalyEvent[]
}

export type CreateTaskPayload = {
  channelId: number
  expectedChannelSourceKey?: string
  startTime: string
  endTime: string
  taskName: string | null
  isLookback?: boolean
  startImmediately?: boolean
  keepEndTime?: boolean
  preferRtspLiveRecording?: boolean
  allowRtspPlaybackExtension?: boolean
}

export type ConflictPreviewRequest =
  | { from: string; until: string }
  | { draft: CreateTaskPayload }
  | { drafts: CreateTaskPayload[] }
  | { taskId: number; startTime?: string; endTime: string }

export type ConflictInterval = {
  startTime: string
  endTime: string
  sources: number
  writers: number
  taskIds: number[]
}

export type ConflictPreview = {
  sourceLimit: number
  writerLimit: number
  peakSources: number
  peakWriters: number
  estimated: boolean
  truncated?: boolean
  conflicts: ConflictInterval[]
}

type TaskTimeExpectation = {
  expectedStartTime?: string
  expectedEndTime?: string
}

export type UpdateTaskTimePayload = TaskTimeExpectation & {
  startTime?: string
  endTime?: string
  displayName?: string
}

export type UpdateTaskEndTimePayload = TaskTimeExpectation & {
  endTime: string
  pendingOnly?: boolean
}

export type RecordingTaskDto = {
  id: number
  channelId: number
  channelName: string
  channelSourceKey?: string | null
  taskName: string
  displayName: string
  isLive: boolean
  isHls: boolean
  isLookback?: boolean // 旧服务端不会返回该字段
  preferRtspLiveRecording?: boolean | null
  allowRtspPlaybackExtension?: boolean | null
  canExtendRtspPlayback?: boolean | null
  startTime: string
  endTime: string
  status: RecordingStatus
  bytesWritten: number
  filePath?: string
  errorMessage?: string
  startedAt?: string
  finishedAt?: string
  currentBitrateKbps?: number
  pcrElapsedSeconds?: number
  tsCheck?: TsCheckSummary
  retryOfTaskId?: number | null
  retryRootTaskId?: number | null
  autoRetryAttempt?: number
  retryNotBefore?: string | null
  timerId?: number
  isSkipped?: boolean
  autoRecRuleId?: number
  autoRecProgramId?: string
  autoRecProgramStart?: string
  autoRecProgramEnd?: string
  autoRecOverride?: boolean
}

export type TaskWaitReason = 'retryBackoff' | 'scheduled' | 'catchup' | 'sourceLimit' | 'writerLimit' | 'dispatch'

export type RecordingSourceBitrate = {
  channelId: number
  channelSourceKey: string
  bitrateKbps: number
}

export type RecordingTaskRuntimeSnapshot = {
  activeSourceCount: number
  sourceLimit: number
  activeWriterCount: number
  writerLimit: number
  pendingReasons: Record<number, TaskWaitReason>
  sharedTaskCounts: Record<number, number>
}

// 定时录制规则：按频道 + 每周几 + 每日时间窗口自动生成录制任务
export type RecordingTimer = {
  id: number
  name: string
  channelId: number
  channelName: string
  url: string
  // "HH:mm"；endTime <= startTime 表示跨午夜窗口
  startTime: string
  endTime: string
  // 7 位布尔，0=周一 … 6=周日
  weekdays: boolean[]
  preOffsetMinutes: number
  postOffsetMinutes: number
  // "yyyy-MM-dd"，null 表示不限
  startDate?: string
  endDate?: string
  enabled: boolean
  lastTriggeredAt?: string
  createdAt: string
}

export type AutoRecBinding = {
  epgChannelId: string
  epgChannelName: string
  channelIds: number[]
}

export type AutoRecRule = {
  id: number
  name: string
  keywords: string[]
  bindings: AutoRecBinding[]
  preOffsetMinutes: number
  postOffsetMinutes: number
  enabled: boolean
  lookAheadDays: number
  suppressedProgramKeys: string[]
  lastSyncAt?: string
  createdAt: string
}

export type AutoRecUpsertPayload = {
  name: string
  keywords: string[]
  bindings: AutoRecBinding[]
  preOffsetMinutes: number
  postOffsetMinutes: number
  enabled: boolean
}

export type TimerUpsertPayload = {
  name: string
  channelId: number
  startTime: string
  endTime: string
  weekdays: boolean[]
  preOffsetMinutes: number
  postOffsetMinutes: number
  startDate?: string | null
  endDate?: string | null
  enabled: boolean
}

export type ChannelConfig = {
  id: number
  name: string
  url: string
  group?: string | null
  sourceKey?: string
}

export type ChannelProbeResult = {
  channelId: number
  accessible: boolean
  videoTracks: TsStreamTrack[]
  audioTracks: TsStreamTrack[]
  resolution?: string
  bitrateKbps?: number
  videoBitrateKbps?: number | null
  audioBitrateKbps?: number | null
  tsVerdict?: 'pass' | 'warning' | 'error' | 'incomplete' | 'unknown'
  errorCount: number
  warningCount: number
  errorMessage?: string
  checkedAt: string
  elapsedSeconds: number
  attempts?: number
}

export type MulticastScanAddressMode = 'template' | 'range'

export type MulticastScanRequest = {
  localAddress?: string | null
  addressMode: MulticastScanAddressMode
  startAddress?: string
  endAddress?: string
  addressTemplate?: string
  ports: string
  durationSeconds: number
  concurrency: number
  skipExisting: boolean
}

export type MulticastScanInterface = {
  name: string
  address: string
  description?: string | null
}

export type MulticastScanResult = {
  id: string
  groupAddress: string
  port: number
  protocol: 'rtp' | 'udp'
  url: string
  serviceName?: string | null
  providerName?: string | null
  programNumber?: number | null
  resolution?: string | null
  bitrateKbps?: number | null
  videoBitrateKbps?: number | null
  audioBitrateKbps?: number | null
  videoTracks: TsStreamTrack[]
  audioTracks: TsStreamTrack[]
  tsVerdict: 'pass' | 'warning' | 'error' | 'incomplete' | 'unknown'
  errorCount: number
  warningCount: number
  packetCount: number
  elapsedSeconds: number
  foundAt: string
  existingChannelId?: number | null
  existingChannelName?: string | null
}

export type MulticastScanSnapshot = {
  status: 'idle' | 'scanning' | 'completed' | 'stopped' | 'failed'
  scanId?: string | null
  request?: MulticastScanRequest | null
  totalTargets: number
  completedTargets: number
  activeTargets: number
  skippedExisting: number
  foundCount: number
  stopping: boolean
  startedAt?: string | null
  finishedAt?: string | null
  elapsedSeconds: number
  errorMessage?: string | null
  results: MulticastScanResult[]
}

export type ChannelRecordingSimulationUpdate = {
  id: string
  channelId: number
  durationSeconds: number
  status: 'running' | 'stopping' | 'stopped' | 'completed' | 'failed'
  elapsedSeconds: number
  bytesReceived: number
  tsCheck?: TsCheckSummary | null
  errorMessage?: string | null
}

export type ChannelDiagnosticsSnapshot = {
  scan?: { id: string; total: number; done: number; stopping: boolean; activeChannelIds: number[] } | null
  probeRevision: string
  probes?: ChannelProbeResult[] | null
  simulations: ChannelRecordingSimulationUpdate[]
}

export type ChannelBulkResult = {
  succeeded: number
  failed: number
  succeededIds: number[]
  failedIds: number[]
}

export type ChannelBulkEditItem = {
  id: number
  name?: string
  url?: string
  group?: string
  clearGroup?: boolean
}

export type ChannelBulkEditFailure = {
  id: number
  message: string
}

export type ChannelBulkEditResult = {
  succeeded: number
  failed: number
  succeededIds: number[]
  failedItems: ChannelBulkEditFailure[]
}

export type BulkTaskResult = {
  succeeded: number
  failed: number
  succeededIds: number[]
  failedIds: number[]
}

export type LogFileInfo = {
  fileName: string
  fileSizeBytes: number
  modifiedAt: string
}

export type LogFileContent = {
  fileName: string
  content: string
  truncated: boolean
  modifiedAt: string
}

export type RecordingFileInfo = {
  taskId?: number | null
  retryRootTaskId?: number | null
  autoRetryAttempt?: number
  recordedDurationSeconds?: number | null
  recordedDurationEstimated?: boolean
  fileName: string
  filePath: string
  fileSizeBytes: number
  recordedAt: string
  isProtected: boolean
}

export type RecordingFileDeleteFailure = {
  fileName: string
  reason: string
}

export type RecordingFileDeleteResult = {
  succeeded: number
  failed: number
  succeededFiles: string[]
  failedItems: RecordingFileDeleteFailure[]
}

export type DiskStatus = {
  totalBytes: number
  freeBytes: number
}

export type SystemStatus = {
  version: string
  latestVersion?: string | null
  updateAvailable?: boolean
  currentUser: string
  systemTime: string
  disk: DiskStatus
}

export type TaskUpdateMessage = {
  type: 'taskUpdated'
  task: RecordingTaskDto
}

export type SystemStatusMessage = {
  type: 'systemStatus'
  status: SystemStatus
}

export type TaskErrorLogEntry = {
  id: number
  revision: number
  taskId: number
  taskName: string
  channelName: string
  fileName?: string
  severity: 'error' | 'warning'
  message: string
  identity: string
  occurredAt?: string | null
  timestamp: string
}

export type TaskErrorLogSnapshot = {
  generation: number
  entries: TaskErrorLogEntry[]
}

export type TaskErrorLogMessage = {
  type: 'taskErrorLog'
  generation: number
  reset: boolean
  entries: TaskErrorLogEntry[]
}

export type WebSocketMessage = TaskUpdateMessage | SystemStatusMessage | TaskErrorLogMessage
