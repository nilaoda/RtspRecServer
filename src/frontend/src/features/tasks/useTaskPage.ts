import { useEffect, useState } from 'react'
import { ApiRequestError, getTask, getTaskHistory } from '../../services/api'
import { useNowGetter } from '../shared/now-context'
import { dayMs } from './task-filters'

type TaskPage = Awaited<ReturnType<typeof getTaskHistory>>
type PageResult = TaskPage & { key: string; error?: string }

// 单任务深链不依赖当前页；已在活动列表中的任务直接使用实时数据。
export function useTaskPage(query: string | null, taskId: string | null, revision: number) {
  const [result, setResult] = useState<PageResult>()
  const getNow = useNowGetter()
  const key = taskId !== null ? `task:${taskId}` : query

  useEffect(() => {
    if (key === null) return
    const params = new URLSearchParams(query ?? '')
    const recent = params.has('finishedOnly')
    const controller = new AbortController()
    const { signal } = controller
    let timer: number
    const load = async () => {
      try {
        let data: TaskPage
        if (taskId !== null) {
          if (!/^[1-9]\d*$/.test(taskId)) throw new ApiRequestError('任务不存在', 404)
          const task = await getTask(taskId, signal)
          data = { items: [task], total: 1, page: 1 }
        } else {
          if (recent) params.set('from', new Date(getNow().getTime() - dayMs).toISOString())
          data = await getTaskHistory(params, signal)
        }
        if (!signal.aborted) setResult({ ...data, key })
      } catch (err) {
        if (signal.aborted) return
        const missing = taskId !== null && err instanceof ApiRequestError && err.status === 404
        setResult({ key, items: [], page: 1, total: 0, error: missing ? '未找到该录制任务' : '加载任务失败，请刷新重试' })
      }
      // 滚动时间范围按分钟刷新，不随录制进度或每秒时钟请求。
      if (recent && !signal.aborted) timer = window.setTimeout(load, 60_000)
    }
    timer = window.setTimeout(load, params.has('q') ? 200 : 0)
    return () => {
      window.clearTimeout(timer)
      controller.abort()
    }
  }, [getNow, key, query, taskId, revision])

  return result?.key === key ? result : undefined
}
