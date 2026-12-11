import type { TaskEditResult } from '../../app/context'
import type { RecordingTaskDto, UpdateTaskEndTimePayload, UpdateTaskTimePayload } from '../../types'
import { normalizeStatus, type RecordingStatusKey } from '../shared/recording-task.ts'
import { compareTaskTimes, serializeTaskFormTime } from './task-form-values.ts'

export const canEditTaskTime = (status: RecordingStatusKey) => status === 'Pending'

export const canEditTaskEndTime = (
  status: RecordingStatusKey,
  isHls: boolean,
  isLive: boolean,
) => status === 'Pending' || (status === 'Recording' && (!isHls || isLive))

export const requiresFutureTaskEnd = (task: RecordingTaskDto) => task.isLive && !task.isLookback

const getEditDisplayName = (task: RecordingTaskDto) => task.displayName || (task.isLive ? 'Live' : 'Playback')

export type TaskEditorSession = {
  token: symbol
  mode: 'time' | 'end'
  original: RecordingTaskDto
  pendingOnly: boolean
  startTime: Date | undefined
  endTime: Date | undefined
  displayName: string
  saving: boolean
  saveError?: string
}

export const createTaskEditorSession = (original: RecordingTaskDto, mode: TaskEditorSession['mode']): TaskEditorSession => ({
  token: Symbol(),
  mode,
  original,
  pendingOnly: canEditTaskTime(normalizeStatus(original.status)),
  startTime: new Date(original.startTime),
  endTime: new Date(original.endTime),
  displayName: getEditDisplayName(original),
  saving: false,
})

type TaskEdit =
  | { kind: 'time'; payload: UpdateTaskTimePayload }
  | { kind: 'end'; payload: UpdateTaskEndTimePayload }
  | { kind: 'invalid'; message: string }
  | { kind: 'unchanged' }

export const prepareTaskEdit = (editor: TaskEditorSession, current: RecordingTaskDto, nowMs: number): TaskEdit => {
  const { mode, original } = editor
  const displayName = editor.displayName.trim()
  if (mode === 'time' && !displayName) {
    return { kind: 'invalid', message: '任务名称不能为空' }
  }
  const nameChanged = mode === 'time' && displayName !== getEditDisplayName(original).trim()
  const startTime = mode === 'time' && editor.startTime
    ? serializeTaskFormTime(editor.startTime, original.startTime)
    : original.startTime
  const endTime = editor.endTime ? serializeTaskFormTime(editor.endTime, original.endTime) : original.endTime
  const startChanged = startTime !== original.startTime
  const endChanged = endTime !== original.endTime

  if (!startChanged && !endChanged) {
    // 名称修改与 EPG/其他窗口推送的时段无关，不提交旧时段，也不做时间校验。
    return nameChanged ? { kind: 'time', payload: { displayName } } : { kind: 'unchanged' }
  }
  if (!(compareTaskTimes(endTime, startTime) > 0)) {
    return { kind: 'invalid', message: '结束时间必须大于开始时间' }
  }
  if (requiresFutureTaskEnd(current) && compareTaskTimes(endTime, new Date(nowMs).toISOString()) <= 0) {
    return { kind: 'invalid', message: '结束时间必须晚于当前时间' }
  }

  const expected = { expectedStartTime: original.startTime, expectedEndTime: original.endTime }
  if (mode === 'end') {
    if (normalizeStatus(current.status) === 'Recording' && current.canExtendRtspPlayback === false &&
        compareTaskTimes(endTime, original.endTime) > 0) {
      return { kind: 'invalid', message: '该 RTSP 回放任务录制中只能缩短，不能延长' }
    }
    return { kind: 'end', payload: { endTime, pendingOnly: editor.pendingOnly, ...expected } }
  }
  return {
    kind: 'time',
    payload: {
      ...(startChanged ? { startTime } : {}),
      ...(endChanged ? { endTime } : {}),
      ...(nameChanged ? { displayName } : {}),
      ...expected,
    },
  }
}

type UpdateEditor = (current: TaskEditorSession) => TaskEditorSession | null

type SetEditor = (update: (current: TaskEditorSession | null) => TaskEditorSession | null) => void

export const updateTaskEditorSession = (setEditor: SetEditor, token: symbol, update: UpdateEditor) => {
  setEditor((current) => current?.token === token ? update(current) : current)
}

// 关闭后可立即编辑另一条任务，甚至重新编辑同一个 ID；旧请求不应写入新窗口。
export const saveTaskEditorSession = async (setEditor: SetEditor, token: symbol, request: () => Promise<TaskEditResult>) => {
  const change = (update: UpdateEditor) => updateTaskEditorSession(setEditor, token, update)
  change((current) => ({ ...current, saving: true, saveError: undefined }))
  try {
    const result = await request()
    if (result === 'saved' || result === 'conflict') change(() => null)
  } catch {
    change((current) => ({ ...current, saveError: '保存失败，请重试' }))
  } finally {
    change((current) => ({ ...current, saving: false }))
  }
}
