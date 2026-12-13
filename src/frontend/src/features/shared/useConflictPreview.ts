import { useEffect, useMemo, useState } from 'react'
import { useAppContext } from '../../app/context'
import { previewTaskConflicts } from '../../services/api'
import type { ConflictPreview, ConflictPreviewRequest } from '../../types'

export function useConflictPreview(request: ConflictPreviewRequest | null) {
  const { scheduleRevision, appConfig } = useAppContext()
  const enabled = request !== null
  const sourceLimit = appConfig?.maxRecordingTasks
  const writerLimit = appConfig?.maxRecordingWriters
  const body = request && JSON.stringify(request)
  const key = useMemo(() => ({ body, scheduleRevision, sourceLimit, writerLimit }),
    [body, scheduleRevision, sourceLimit, writerLimit])
  const [result, setResult] = useState<{ key: typeof key; preview: ConflictPreview | null }>()

  useEffect(() => {
    if (!key.body) return
    const payload: ConflictPreviewRequest = JSON.parse(key.body)
    const controller = new AbortController()
    const { signal } = controller
    const load = async () => {
      try {
        const preview = await previewTaskConflicts(payload, signal)
        if (!signal.aborted) setResult({ key, preview: Array.isArray(preview?.conflicts) ? preview : null })
      } catch {
        if (!signal.aborted) setResult({ key, preview: null })
      }
      if (!signal.aborted) timer = window.setTimeout(load, 60_000)
    }
    let timer = window.setTimeout(load, 250)
    return () => {
      window.clearTimeout(timer)
      controller.abort()
    }
  }, [key])

  const current = result?.key === key ? result : null
  return { preview: current?.preview ?? null, loading: enabled && !current, error: current?.preview === null }
}
