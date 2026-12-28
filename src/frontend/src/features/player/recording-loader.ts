export const TS_PACKET_SIZE = 188

export const alignRecordingOffset = (offset: number, fileSize: number) => {
  if (!Number.isFinite(fileSize) || fileSize <= 0) {
    return 0
  }
  const maxOffset = Math.max(0, Math.floor((fileSize - 1) / TS_PACKET_SIZE) * TS_PACKET_SIZE)
  if (!Number.isFinite(offset) || offset <= 0) {
    return 0
  }
  return Math.min(Math.floor(offset / TS_PACKET_SIZE) * TS_PACKET_SIZE, maxOffset)
}

export const recordingOffsetForTime = (seconds: number, duration: number, fileSize: number) => {
  if (!Number.isFinite(seconds) || !Number.isFinite(duration) || duration <= 0) {
    return 0
  }
  const ratio = Math.min(1, Math.max(0, seconds / duration))
  return alignRecordingOffset(Math.floor(ratio * fileSize), fileSize)
}

type LoaderDataSource = {
  url?: string
  filesize?: number
}

type LoaderRange = {
  from: number
  to: number
}

type LoaderErrorInfo = {
  code: number
  msg: string
}

const parseContentRangeTotal = (header: string | null) => {
  if (!header) {
    return undefined
  }
  const match = /(?:^|\s)(?:bytes\s+)?(?:\d+-\d+|\*)\/(\d+|\*)$/i.exec(header.trim())
  if (!match || match[1] === '*') {
    return undefined
  }
  const total = Number(match[1])
  return Number.isFinite(total) && total > 0 ? total : undefined
}

/**
 * 从录制文件的指定字节偏移开始按 HTTP Range 收流。
 * 只把相对偏移交给 mpegts.js（byteStart 从 0 开始），这样 TS 解复用器能正常探测和初始化。
 */
export const createRecordingRangeLoader = (
  startOffset: number,
  onProgress?: (absoluteOffset: number) => void,
) => {
  const normalizedStart = Math.max(0, Math.floor(startOffset / TS_PACKET_SIZE) * TS_PACKET_SIZE)

  return class RecordingRangeLoader {
    private _status = 0
    private _abortController: AbortController | null = null
    private _aborted = false

    onContentLengthKnown: ((contentLength: number) => void) | null = null
    onURLRedirect: ((url: string) => void) | null = null
    onDataArrival: ((chunk: ArrayBuffer, byteStart: number, receivedLength?: number) => void) | null = null
    onError: ((type: string, info: LoaderErrorInfo) => void) | null = null
    onComplete: ((rangeFrom: number, rangeTo: number) => void) | null = null

    get type() {
      return 'recording-range-loader'
    }

    get status() {
      return this._status
    }

    get needStashBuffer() {
      return true
    }

    isWorking() {
      return this._status === 1 || this._status === 2
    }

    open(dataSource: LoaderDataSource, range: LoaderRange) {
      const url = dataSource.url
      if (!url) {
        this.fail('Exception', '录制地址为空')
        return
      }

      this._aborted = false
      const relativeFrom = Math.max(0, Math.floor(range?.from ?? 0))
      const absoluteFrom = normalizedStart + relativeFrom
      const controller = new AbortController()
      this._abortController = controller
      this._status = 1

      const headers = new Headers()
      headers.set('Range', `bytes=${absoluteFrom}-`)

      void fetch(url, { method: 'GET', headers, signal: controller.signal, cache: 'no-store' })
        .then(async (response) => {
          if (this._aborted || controller.signal.aborted) {
            void response.body?.cancel()
            return
          }
          if (!response.ok || (absoluteFrom > 0 && response.status !== 206)) {
            this.fail('HttpStatusCodeInvalid', `HTTP ${response.status}`)
            return
          }

          const totalSize = parseContentRangeTotal(response.headers.get('Content-Range'))
            ?? (typeof dataSource.filesize === 'number' ? normalizedStart + dataSource.filesize : undefined)
          if (totalSize !== undefined) {
            this.onContentLengthKnown?.(Math.max(0, totalSize - normalizedStart))
          }

          const reader = response.body?.getReader()
          if (!reader) {
            this.fail('Exception', '浏览器不支持流式读取响应')
            return
          }

          let received = 0
          let lastProgressAt = 0
          while (true) {
            const result = await reader.read()
            if (this._aborted || controller.signal.aborted) {
              await reader.cancel().catch(() => {})
              return
            }
            if (result.done) {
              break
            }
            const value = result.value
            if (!value || value.byteLength === 0) {
              continue
            }
            const chunk = value.byteOffset === 0 && value.byteLength === value.buffer.byteLength
              ? value.buffer as ArrayBuffer
              : value.slice().buffer
            const byteStart = relativeFrom + received
            received += chunk.byteLength
            this._status = 2
            this.onDataArrival?.(chunk, byteStart, received)

            const now = performance.now()
            if (onProgress && (now - lastProgressAt >= 200 || (totalSize !== undefined && absoluteFrom + received >= totalSize))) {
              lastProgressAt = now
              onProgress(Math.min(absoluteFrom + received, totalSize ?? Number.MAX_SAFE_INTEGER))
            }
          }

          if (this._aborted || controller.signal.aborted) {
            return
          }
          this._status = 4
          this.onComplete?.(relativeFrom, relativeFrom + received - 1)
          if (onProgress && totalSize !== undefined) {
            onProgress(totalSize)
          }
        })
        .catch((error: unknown) => {
          if (this._aborted || controller.signal.aborted) {
            return
          }
          this.fail('Exception', error instanceof Error ? error.message : '网络请求失败')
        })
    }

    abort() {
      this._aborted = true
      this._abortController?.abort()
      this._abortController = null
      this._status = 0
    }

    destroy() {
      this.abort()
      this.onContentLengthKnown = null
      this.onURLRedirect = null
      this.onDataArrival = null
      this.onError = null
      this.onComplete = null
    }

    private fail(type: string, message: string) {
      this._status = 3
      this.onError?.(type, { code: -1, msg: message })
    }
  }
}
