import { useEffect, useState } from 'react'
import { useAppContext } from '../../app/context'
import { getSourceBitrates } from '../../services/api'
import { forecastStorage, indexBitrates } from './storage-forecast'

export function useStorageForecast(now: number, includeDraft = false) {
  const { tasks, taskRevision, systemStatus } = useAppContext()
  const enabled = includeDraft || tasks.length > 0
  const [rates, setRates] = useState(() => indexBitrates([]))

  // 只在概览有任务或创建弹窗挂载时查询，进度推送和时钟更新只计算活动任务。
  useEffect(() => {
    if (!enabled) return
    const controller = new AbortController()
    const { signal } = controller
    getSourceBitrates(signal).then(items => {
      if (!signal.aborted) setRates(indexBitrates(items))
    }).catch(() => {
      if (!signal.aborted) setRates(indexBitrates([]))
    })
    return () => controller.abort()
  }, [enabled, taskRevision])

  const disk = systemStatus?.disk
  const forecast = taskRevision ? forecastStorage(tasks, rates, now) : { addedBytes: null, missing: 0 }
  return { ...forecast, rates, disk: disk && disk.totalBytes > 0 ? disk : null }
}
