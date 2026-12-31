import type { Player as WasmPlayer } from 'decoder-wasm'

type SDK = typeof import('decoder-wasm')
export type { WasmPlayer }

export const loadDecoder = async (): Promise<SDK> => {
  const base = new URL(import.meta.env.BASE_URL, document.baseURI)
  const url = new URL('decoder-wasm/index.js', base)
  return import(/* @vite-ignore */ url.href)
}

export const needsSoftwareVideo = (codec: string | undefined, mse: boolean, interlaced = false) =>
  ['avs+', 'avsplus', 'avs2', 'mpeg2video', 'mpeg2'].includes(codec ?? '') ||
  (codec === 'h264' && (!mse || interlaced))

export function autoCanvasLimit(width: number, height: number, pixelRatio: number) {
  // 与 decoder_wasm Demo 一致，扣除 16:9 画面之外的黑边。
  const pixels = Math.min(width, height * 16 / 9) * pixelRatio
  if (!pixels) return
  if (pixels <= 1280) return 1280
  if (pixels <= 2560) return 1920
  return Infinity
}

export function watchCanvasSize(stage: HTMLElement, player: WasmPlayer, signal: AbortSignal) {
  const update = () => {
    const limit = autoCanvasLimit(stage.clientWidth, stage.clientHeight, window.devicePixelRatio)
    if (limit !== undefined) player.setCanvasLimit(limit)
  }
  update()
  const observer = new ResizeObserver(update)
  observer.observe(stage)
  window.addEventListener('resize', update, { signal })
  signal.addEventListener('abort', () => observer.disconnect(), { once: true })
}

export const supportsDolby = (codec: string) => {
  const mime = codec === 'eac3' ? 'audio/mp4; codecs="ec-3"' : 'audio/mp4; codecs="ac-3"'
  const managed = (window as Window & { ManagedMediaSource?: typeof MediaSource }).ManagedMediaSource
  return window.MediaSource?.isTypeSupported?.(mime) || managed?.isTypeSupported?.(mime)
}

export const codecLabel = (codec?: string | null) => {
  const labels: Record<string, string> = {
    'avs+': 'AVS+', avsplus: 'AVS+', avs2: 'AVS2', avs3: 'AVS3',
    mpeg1: 'MPEG-1', mpeg1video: 'MPEG-1', mpeg2: 'MPEG-2', mpeg2video: 'MPEG-2',
    h264: 'H.264', avc: 'H.264', hevc: 'HEVC', h265: 'HEVC',
    aac: 'AAC', 'aac-latm': 'AAC', ac3: 'AC-3', eac3: 'E-AC-3', 'mpeg-audio': 'MP2',
  }
  return codec ? labels[codec.toLowerCase()] ?? codec.toUpperCase() : undefined
}

// 使用列表中的长度作为此次播放的快照，正在录制的文件总长度可持续增长。
export function recordingSource(url: string, size: number, onProgress: (offset: number) => void) {
  if (!size) return url
  let lastProgress = 0
  return {
    size,
    async readRange(start: number, end: number, signal?: AbortSignal) {
      const response = await fetch(url, {
        headers: { Range: `bytes=${start}-${end - 1}` },
        cache: 'no-store',
        signal,
      })
      if (response.status !== 206 ||
          !response.headers.get('Content-Range')?.startsWith(`bytes ${start}-${end - 1}/`)) {
        await response.body?.cancel()
        throw new Error(`录像分段读取失败（HTTP ${response.status}）`)
      }
      const data = await response.arrayBuffer()
      const now = performance.now()
      if (!signal?.aborted && (now - lastProgress >= 200 || end === size)) {
        lastProgress = now
        onProgress(end)
      }
      return data
    },
  }
}

export type WasmSettings = {
  renderBackend: 'webgpu' | 'webgl2'
  threads: 'auto' | number
  skipNonReferenceFrames?: 'auto' | boolean
}

const wasmStorageKey = 'rtsp_player_avs2'

type GpuNavigator = {
  gpu?: {
    requestAdapter?: () => Promise<unknown | null>
  }
}

const getWebGpu = () => {
  if (typeof window === 'undefined' || !window.isSecureContext || typeof navigator === 'undefined') {
    return undefined
  }
  const gpu = (navigator as unknown as GpuNavigator).gpu
  return typeof gpu?.requestAdapter === 'function' ? gpu : undefined
}

export function hasWebGpuApi() {
  return getWebGpu() !== undefined
}

export async function detectWebGpuSupport(): Promise<boolean> {
  const gpu = getWebGpu()
  const requestAdapter = gpu?.requestAdapter
  if (!gpu || !requestAdapter) return false
  try {
    const adapter = await requestAdapter.call(gpu)
    return adapter != null
  } catch {
    return false
  }
}

export function supportsAvs2Threads() {
  return location.protocol === 'https:' && window.isSecureContext &&
    window.crossOriginIsolated && typeof SharedArrayBuffer !== 'undefined'
}

export function readWasmSettings(): WasmSettings {
  try {
    const { renderBackend, threads, skipNonReferenceFrames } = JSON.parse(localStorage.getItem(wasmStorageKey) ?? '{}')
    return {
      renderBackend: renderBackend === 'webgl2' ? 'webgl2' : 'webgpu',
      threads: Number.isInteger(threads) && threads >= 1 && threads <= 8 ? threads : 'auto',
      skipNonReferenceFrames: typeof skipNonReferenceFrames === 'boolean' || skipNonReferenceFrames === 'auto'
        ? skipNonReferenceFrames : undefined,
    }
  } catch {
    return { threads: 'auto', renderBackend: 'webgpu' }
  }
}

export function saveWasmSettings(settings: WasmSettings) {
  try {
    localStorage.setItem(wasmStorageKey, JSON.stringify(settings))
  } catch {
    // 浏览器禁用存储时，仍可对当前播放器应用设置。
  }
}

export async function seekWasmRecording(player: WasmPlayer, seconds: number, offset: number) {
  if (seconds > 0) {
    try {
      await player.seek(seconds)
      return
    } catch (error) {
      if (!(error instanceof Error && 'code' in error && error.code === 'DURATION_UNKNOWN')) throw error
    }
  }
  await player.seekBytes(offset)
}
