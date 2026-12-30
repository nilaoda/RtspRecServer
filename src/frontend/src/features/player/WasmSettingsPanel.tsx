import { useEffect, useState } from 'react'
import { PopoverContent } from '@/components/ui/popover'
import {
  detectWebGpuSupport, hasWebGpuApi, supportsAvs2Threads, type WasmSettings,
} from './decoder.ts'

const strategies = [
  { value: undefined, name: '默认', hint: '多线程完整解码，单线程按分辨率和帧率自动判断。' },
  { value: 'auto', name: '自动跳帧', hint: '画面达到 600 万像素且帧率达到 45 fps 时，跳过非参考帧。' },
  { value: false, name: '完整解码', hint: '解码每一帧，保留原始帧率。' },
  { value: true, name: '跳过非参考帧', hint: '只解码参考帧，减轻处理器负担，画面帧率会降低。' },
] as const

type Props = {
  container: HTMLElement
  settings: WasmSettings
  activeThreads?: number
  onApply: (settings: WasmSettings) => void
}

export default function WasmSettingsPanel({ container, settings, activeThreads, onApply }: Props) {
  const [webgpuAvailable, setWebgpuAvailable] = useState<boolean | null>(() => hasWebGpuApi() ? null : false)
  const [renderBackend, setRenderBackend] = useState(settings.renderBackend)
  const [threads, setThreads] = useState(settings.threads)
  const [strategy, setStrategy] = useState(() =>
    strategies.find(item => item.value === settings.skipNonReferenceFrames) ?? strategies[0])
  const available = supportsAvs2Threads()
  const effectiveBackend = webgpuAvailable === true ? renderBackend : 'webgl2'
  const savedBackend = webgpuAvailable === true ? settings.renderBackend : 'webgl2'
  const changed = savedBackend !== effectiveBackend ||
    settings.threads !== threads || settings.skipNonReferenceFrames !== strategy.value
  const selectClass = 'h-8 w-36 rounded-md border border-white/15 bg-neutral-800 px-2 text-xs text-white disabled:opacity-60'

  useEffect(() => {
    if (webgpuAvailable !== null) return
    let cancelled = false
    void detectWebGpuSupport().then(capable => {
      if (cancelled) return
      setWebgpuAvailable(capable)
      if (!capable) setRenderBackend('webgl2')
    })
    return () => { cancelled = true }
  }, [webgpuAvailable])

  return (
    <PopoverContent
      container={container}
      collisionBoundary={container}
      collisionPadding={6}
      side="top"
      align="end"
      sideOffset={8}
      aria-label="软解播放设置"
      className="max-h-[var(--radix-popover-content-available-height)] w-64 max-w-[calc(100vw-24px)] space-y-3 overflow-auto rounded-xl border-white/15 bg-neutral-950/95 p-3 text-xs text-white shadow-xl backdrop-blur-md [color-scheme:dark]"
    >
      <div className="flex items-center justify-between">
        <strong className="text-sm font-medium">软解播放设置</strong>
        {activeThreads != null && <span className="text-white/60">AVS2 · {activeThreads} 线程</span>}
      </div>
      {webgpuAvailable === true ? (
        <>
          <label className="flex items-center justify-between">
            渲染后端
            <select
              className={selectClass}
              value={renderBackend}
              onChange={event => setRenderBackend(event.target.value === 'webgl2' ? 'webgl2' : 'webgpu')}
            >
              <option value="webgpu">WebGPU 优先</option>
              <option value="webgl2">WebGL2</option>
            </select>
          </label>
          {renderBackend === 'webgpu' && (
            <p className="leading-5 text-white/65">支持时自动输出 HDR，WebGPU 不可用时回退到 WebGL2。</p>
          )}
        </>
      ) : (
        <>
          <div className="flex items-center justify-between">
            <span>渲染后端</span>
            <span className="text-white/65">{webgpuAvailable === null ? '检测中…' : 'WebGL2'}</span>
          </div>
          {webgpuAvailable === false && (
            <p className="leading-5 text-white/65">当前环境使用 WebGL2 渲染。</p>
          )}
        </>
      )}
      {activeThreads != null && (
        <>
          <label className="flex items-center justify-between">
            线程数
            <select
              className={selectClass}
              disabled={!available}
              value={available ? threads : 1}
              onChange={event => setThreads(event.target.value === 'auto' ? 'auto' : Number(event.target.value))}
            >
              <option value="auto">自动</option>
              {[1, 2, 3, 4, 5, 6, 7, 8].map(count => <option key={count} value={count}>{count} 线程</option>)}
            </select>
          </label>
          {!available && <p className="text-white/65">多线程需要 HTTPS 和跨源隔离。</p>}
          <label className="flex items-center justify-between">
            跳帧策略
            <select
              className={selectClass}
              value={strategy.name}
              onChange={event => setStrategy(strategies[event.target.selectedIndex])}
            >
              {strategies.map(item => <option key={item.name}>{item.name}</option>)}
            </select>
          </label>
          <p className="leading-5 text-white/65">{strategy.hint}</p>
        </>
      )}
      <button
        type="button"
        disabled={!changed}
        onClick={() => onApply({ renderBackend: effectiveBackend, threads, skipNonReferenceFrames: strategy.value })}
        className="h-8 w-full rounded-md bg-white font-medium text-black hover:bg-white/90 disabled:opacity-40"
      >
        应用并重新加载
      </button>
    </PopoverContent>
  )
}
