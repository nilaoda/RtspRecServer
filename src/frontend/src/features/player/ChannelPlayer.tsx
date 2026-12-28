import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import mpegts from 'mpegts.js'
import { AlertTriangle, Loader2, Maximize2, Minimize2, Play, RefreshCw } from 'lucide-react'
import { toast } from 'sonner'

import { Button } from '@/components/ui/button'
import { cn } from '@/lib/utils'
import type { ChannelConfig, ChannelProbeResult } from '../../types'
import type { CurrentProgramInfo } from '../epg/types/epg'
import { formatProgramTime, getProgramProgress } from '../epg/lib/schedule'
import ChannelLogo from '../shared/ChannelLogo'
import { formatDuration } from '../shared/format'
import { playbackUrls } from '../shared/m3u-download'
import { useNow } from '../shared/now-context'
import { channelPlaybackPath, getPlayerCodecMeta, type RuntimeMediaInfo } from './lib.ts'

type MpegtsPlayer = ReturnType<typeof mpegts.createPlayer>
type PlaybackStatus = 'idle' | 'loading' | 'playing' | 'error'

type FullscreenDocument = Document & {
  webkitFullscreenElement?: Element | null
  webkitExitFullscreen?: () => Promise<void> | void
}

type FullscreenElement = HTMLElement & {
  webkitRequestFullscreen?: () => Promise<void> | void
}

type FullscreenVideoElement = HTMLVideoElement & {
  webkitEnterFullscreen?: () => void
}

type ChannelPlayerProps = {
  channel: ChannelConfig
  probe?: ChannelProbeResult
  program: CurrentProgramInfo | null
  signingEnabled: boolean
  autoStart?: boolean
  onStart?: () => void
  playPath?: string
}

const hasHevcTracks = (probe?: ChannelProbeResult) =>
  probe?.videoTracks?.some((track) => /hevc|h\.?265/i.test(track.label)) ?? false

const hasAc3Tracks = (probe?: ChannelProbeResult) =>
  probe?.audioTracks?.some((track) => /^(ac-3|e-?ac-3)/i.test(track.label.trim())) ?? false

type MseCapability = {
  isTypeSupported?: (mimeType: string) => boolean
}

const supportsAc3Mse = () => {
  try {
    const view = window as Window & {
      ManagedMediaSource?: MseCapability
      MediaSource?: MseCapability
    }
    return [view.MediaSource, view.ManagedMediaSource].some((source) =>
      source?.isTypeSupported?.('audio/mp4; codecs="ac-3"') ||
      source?.isTypeSupported?.('audio/mp4; codecs="ec-3"'))
  } catch {
    return false
  }
}

const isAc3MseError = (detail: string, info: unknown) => {
  if (detail !== mpegts.ErrorDetails.MEDIA_MSE_ERROR) {
    return false
  }
  const message = info && typeof info === 'object' && 'msg' in info
    ? String((info as { msg?: unknown }).msg ?? '')
    : String(info ?? '')
  return /ac-?3|ec-?3/i.test(message)
}

const describeVideoError = (error: MediaError | null) => {
  switch (error?.code) {
    case MediaError.MEDIA_ERR_ABORTED:
      return '播放已中止，请重试。'
    case MediaError.MEDIA_ERR_NETWORK:
      return '网络错误，无法继续读取频道流。'
    case MediaError.MEDIA_ERR_DECODE:
      return '浏览器无法解码该频道流，请改用其他浏览器或外部播放器。'
    case MediaError.MEDIA_ERR_SRC_NOT_SUPPORTED:
      return '当前浏览器不支持该频道的媒体格式，请改用其他浏览器或外部播放器。'
    default:
      return '播放失败，请稍后重试。'
  }
}

const describePlayerError = (type: string, detail: string, info: unknown, isHevc: boolean) => {
  if (type === mpegts.ErrorTypes.NETWORK_ERROR) {
    if (detail === mpegts.ErrorDetails.NETWORK_STATUS_CODE_INVALID) {
      return '频道流请求失败，请检查频道地址或服务端状态。'
    }
    if (detail === mpegts.ErrorDetails.NETWORK_TIMEOUT) {
      return '连接频道超时，请检查上游源是否可用。'
    }
    if (detail === mpegts.ErrorDetails.NETWORK_UNRECOVERABLE_EARLY_EOF) {
      return '频道流提前中断，请稍后重试。'
    }
    return '无法连接到频道流，请检查网络或频道源。'
  }

  if (type === mpegts.ErrorTypes.MEDIA_ERROR) {
    if (
      detail === mpegts.ErrorDetails.MEDIA_CODEC_UNSUPPORTED ||
      detail === mpegts.ErrorDetails.MEDIA_MSE_ERROR
    ) {
      return isHevc
        ? '当前浏览器或系统不支持 HEVC 解码，请改用 Safari、支持 HEVC 的浏览器或外部播放器。'
        : '当前浏览器不支持该频道的编码格式，请改用其他浏览器或外部播放器。'
    }
    if (
      detail === mpegts.ErrorDetails.MEDIA_FORMAT_UNSUPPORTED ||
      detail === mpegts.ErrorDetails.MEDIA_FORMAT_ERROR
    ) {
      return '频道流格式无法识别，暂时无法播放。'
    }
    return isHevc
      ? '浏览器解码 HEVC 失败，请改用 Safari、支持 HEVC 的浏览器或外部播放器。'
      : '浏览器无法解码该频道流，请改用其他浏览器或外部播放器。'
  }

  if (typeof info === 'string' && info.trim()) {
    return `播放失败：${info}`
  }
  return '播放失败，请稍后重试。'
}

export default function ChannelPlayer({
  channel,
  probe,
  program,
  signingEnabled,
  autoStart = true,
  onStart,
  playPath,
}: ChannelPlayerProps) {
  const videoRef = useRef<HTMLVideoElement>(null)
  const stageRef = useRef<HTMLDivElement>(null)
  const [reloadKey, setReloadKey] = useState(0)
  const [status, setStatus] = useState<PlaybackStatus>(autoStart ? 'loading' : 'idle')
  const [errorMessage, setErrorMessage] = useState('')
  const [needsPlay, setNeedsPlay] = useState(false)
  const [mediaInfo, setMediaInfo] = useState<RuntimeMediaInfo>()
  const [isFullscreen, setIsFullscreen] = useState(false)
  const [autoMuted, setAutoMuted] = useState(false)
  const now = useNow().getTime()
  // 检测档案可能在播放开始后才到达，只用于错误提示与能力预检，不因刷新档案重连播放器。
  const probeRef = useRef(probe)

  useEffect(() => {
    probeRef.current = probe
  }, [probe])

  useEffect(() => {
    if (!autoStart) {
      return
    }
    const video = videoRef.current
    if (!video) {
      return
    }

    let cancelled = false
    let player: MpegtsPlayer | null = null

    const fail = (message: string) => {
      if (cancelled) {
        return
      }
      setStatus('error')
      setErrorMessage(message)
    }

    const handlePlaying = () => {
      if (cancelled) {
        return
      }
      setStatus('playing')
      setNeedsPlay(false)
    }

    const handleVideoError = () => {
      if (cancelled) {
        return
      }
      fail(describeVideoError(video.error))
    }

    video.addEventListener('playing', handlePlaying)
    video.addEventListener('error', handleVideoError)

    const start = async () => {
      try {
        const features = mpegts.getFeatureList()
        if (!features.mseLivePlayback) {
          fail('当前浏览器不支持在线视频流播放（MSE），请使用新版浏览器或外部播放器。')
          return
        }
        if (hasHevcTracks(probeRef.current) && !features.mseH265Playback) {
          fail('当前浏览器或系统不支持 HEVC 解码，请改用 Safari、支持 HEVC 的浏览器或外部播放器。')
          return
        }

        const urls = await playbackUrls([playPath ?? channelPlaybackPath(channel.id)], signingEnabled)
        if (cancelled) {
          return
        }
        const url = urls[0]
        if (!url) {
          fail('获取播放链接失败，请检查认证配置或稍后重试。')
          return
        }

        const disableAudio =
          autoMuted || (hasAc3Tracks(probeRef.current) && !supportsAc3Mse())
        player = mpegts.createPlayer(
          {
            type: 'mse',
            isLive: true,
            url,
            ...(disableAudio ? { hasAudio: false } : {}),
          },
          {
            enableWorker: true,
            liveBufferLatencyChasing: true,
            autoCleanupSourceBuffer: true,
          },
        )
        player.on(mpegts.Events.ERROR, (type: string, detail: string, info: unknown) => {
          if (!disableAudio && isAc3MseError(detail, info)) {
            setStatus('loading')
            setAutoMuted(true)
            return
          }
          fail(describePlayerError(type, detail, info, hasHevcTracks(probeRef.current)))
        })
        player.on(mpegts.Events.MEDIA_INFO, (info: RuntimeMediaInfo) => {
          if (cancelled) {
            return
          }
          setMediaInfo({
            width: info.width,
            height: info.height,
            fps: info.fps,
            profile: info.profile,
            videoCodec: info.videoCodec,
            audioCodec: info.audioCodec,
          })
        })
        player.attachMediaElement(video)
        player.load()

        try {
          await video.play()
        } catch (error) {
          if (!cancelled && error instanceof DOMException && error.name === 'NotAllowedError') {
            setNeedsPlay(true)
          }
        }
      } catch (error) {
        if (cancelled) {
          return
        }
        fail(error instanceof Error ? `播放器初始化失败：${error.message}` : '播放器初始化失败，请稍后重试。')
      }
    }

    void start()

    return () => {
      cancelled = true
      video.removeEventListener('playing', handlePlaying)
      video.removeEventListener('error', handleVideoError)
      if (player) {
        try {
          player.pause()
          player.unload()
          player.detachMediaElement()
          player.destroy()
        } catch {
          // 释放失败不影响页面切换
        }
        player = null
      }
      try {
        video.pause()
        video.removeAttribute('src')
        video.load()
      } catch {
        // 忽略重置播放器时的异常
      }
    }
  }, [autoMuted, autoStart, channel.id, channel.url, playPath, reloadKey, signingEnabled])

  useEffect(() => {
    const doc = document as FullscreenDocument
    const handleFullscreenChange = () => {
      setIsFullscreen((doc.fullscreenElement ?? doc.webkitFullscreenElement) === stageRef.current)
    }
    document.addEventListener('fullscreenchange', handleFullscreenChange)
    document.addEventListener('webkitfullscreenchange', handleFullscreenChange)
    return () => {
      document.removeEventListener('fullscreenchange', handleFullscreenChange)
      document.removeEventListener('webkitfullscreenchange', handleFullscreenChange)
    }
  }, [])

  const toggleFullscreen = useCallback(async () => {
    const doc = document as FullscreenDocument
    const stage = stageRef.current as FullscreenElement | null
    const video = videoRef.current as FullscreenVideoElement | null
    try {
      if (doc.fullscreenElement ?? doc.webkitFullscreenElement) {
        if (document.exitFullscreen) {
          await document.exitFullscreen()
        } else {
          await doc.webkitExitFullscreen?.()
        }
        return
      }

      if (stage?.requestFullscreen) {
        await stage.requestFullscreen()
      } else if (stage?.webkitRequestFullscreen) {
        await stage.webkitRequestFullscreen()
      } else if (video?.webkitEnterFullscreen) {
        video.webkitEnterFullscreen()
      } else {
        toast.error('当前浏览器不支持全屏播放')
      }
    } catch {
      toast.error('无法进入全屏')
    }
  }, [])

  const handlePlay = useCallback(() => {
    const video = videoRef.current
    if (!video) {
      return
    }
    setNeedsPlay(false)
    void video.play().catch(() => {
      setNeedsPlay(true)
      toast.error('浏览器阻止了自动播放，请点击视频播放按钮')
    })
  }, [])

  const retry = useCallback(() => {
    setStatus('loading')
    setErrorMessage('')
    setNeedsPlay(false)
    setMediaInfo(undefined)
    setReloadKey((key) => key + 1)
  }, [])

  const meta = useMemo(() => getPlayerCodecMeta(probe, mediaInfo), [probe, mediaInfo])
  const bitrateItems = meta.videoBitrate || meta.audioBitrate
    ? [
        { label: '视频码率', value: meta.videoBitrate },
        { label: '音频码率', value: meta.audioBitrate },
      ]
    : [{ label: '码率', value: meta.bitrate }]
  const metaItems = [
    { label: '编码', value: meta.codec },
    { label: '分辨率', value: meta.resolution },
    { label: '扫描', value: meta.scan },
    ...bitrateItems,
    { label: '帧率', value: meta.fps },
  ].filter((item): item is { label: string; value: string } => Boolean(item.value))

  const progress = program ? getProgramProgress(program.program, now) : 0
  const remaining = program ? Math.max(0, program.endTime.getTime() - now) : 0
  const protocol = channel.url.split('://')[0]?.toUpperCase()
  const subtitle = [channel.group?.trim(), protocol].filter(Boolean).join(' · ')
  const audioNotice = !supportsAc3Mse() && (hasAc3Tracks(probe) || autoMuted)
    ? '当前浏览器不支持 AC-3 音轨解码，将无声播放；请改用其他浏览器或外部播放器。'
    : null

  return (
    <section className="flex min-h-0 flex-1 flex-col">
      <div
        ref={stageRef}
        className={cn(
          'relative flex min-h-0 flex-1 items-center justify-center overflow-hidden bg-black',
          isFullscreen ? 'h-full w-full' : 'rounded-xl border border-border/70 shadow-sm',
        )}
      >
        <video
          key={channel.id}
          ref={videoRef}
          className="h-full w-full bg-black object-contain"
          controls={status !== 'idle'}
          autoPlay={autoStart}
          playsInline
          preload="auto"
          aria-label={`${channel.name} 直播播放器`}
        />

        <div className="pointer-events-none absolute inset-x-0 top-0 z-30 flex items-start justify-between gap-3 bg-gradient-to-b from-black/75 via-black/30 to-transparent p-3 sm:p-4">
          <div className="flex min-w-0 items-center gap-2.5">
            <span className="dark inline-flex shrink-0 items-center justify-center rounded-md border border-white/10 bg-black/35 p-1 backdrop-blur-sm">
              <ChannelLogo name={channel.name} className="h-7 w-12" fallbackClassName="text-[11px]" />
            </span>
            <div className="min-w-0">
              <div className="flex items-center gap-2">
                <span className="truncate text-sm font-semibold text-white drop-shadow sm:text-base" title={channel.name}>
                  {channel.name}
                </span>
                {status === 'playing' && (
                  <span className="inline-flex shrink-0 items-center gap-1 rounded bg-red-500/90 px-1.5 py-0.5 text-[10px] font-semibold leading-none text-white">
                    <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-white" />
                    直播
                  </span>
                )}
              </div>
              {subtitle && <span className="block truncate text-[11px] text-white/70">{subtitle}</span>}
            </div>
          </div>
          {status !== 'idle' && (
            <div className="pointer-events-auto flex shrink-0 items-center gap-1.5">
              <button
                type="button"
                onClick={retry}
                className="inline-flex h-8 w-8 items-center justify-center rounded-md border border-white/10 bg-black/40 text-white/80 backdrop-blur-sm transition-colors hover:bg-black/65 hover:text-white focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-white/60"
                title="重新连接"
                aria-label="重新连接"
              >
                <RefreshCw className={cn('h-4 w-4', status === 'loading' && 'animate-spin')} />
              </button>
              <button
                type="button"
                onClick={() => void toggleFullscreen()}
                className="inline-flex h-8 w-8 items-center justify-center rounded-md border border-white/10 bg-black/40 text-white/80 backdrop-blur-sm transition-colors hover:bg-black/65 hover:text-white focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-white/60"
                title={isFullscreen ? '退出全屏' : '全屏'}
                aria-label={isFullscreen ? '退出全屏' : '全屏'}
              >
                {isFullscreen ? <Minimize2 className="h-4 w-4" /> : <Maximize2 className="h-4 w-4" />}
              </button>
            </div>
          )}
        </div>

        {(status === 'playing' || status === 'idle') && (program || metaItems.length > 0 || audioNotice) && (
          <div className={cn(
            'pointer-events-none absolute inset-x-3 z-20 flex justify-center sm:inset-x-4',
            status === 'idle' ? 'bottom-3 sm:bottom-4' : 'bottom-14 sm:bottom-16',
          )}>
            <div className="w-full max-w-3xl rounded-lg border border-white/10 bg-black/65 px-3 py-2.5 text-white shadow-lg backdrop-blur-md sm:px-4 sm:py-3">
              {audioNotice && (
                <div className={cn(
                  'flex items-start gap-1.5 text-[11px] leading-4 text-amber-200',
                  (program || metaItems.length > 0) && 'mb-2',
                )}>
                  <AlertTriangle className="mt-0.5 h-3.5 w-3.5 shrink-0" />
                  <span>{audioNotice}</span>
                </div>
              )}
              {program && (
                <div className="space-y-1.5">
                  <div className="flex items-start gap-2 sm:items-center">
                    <span className="mt-0.5 inline-flex shrink-0 items-center gap-1 rounded bg-red-500/90 px-1.5 py-0.5 text-[10px] font-semibold leading-none sm:mt-0">
                      <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-white" />
                      正在播出
                    </span>
                    <span
                      className="min-w-0 flex-1 truncate text-sm font-semibold sm:text-base"
                      title={program.program.title}
                    >
                      {program.program.title}
                    </span>
                    <span className="shrink-0 font-mono text-[11px] text-white/75">
                      {formatProgramTime(program.startTime)}–{formatProgramTime(program.endTime)}
                    </span>
                  </div>
                  {program.program.description && (
                    <p className="hidden line-clamp-2 text-xs leading-5 text-white/70 sm:block">
                      {program.program.description}
                    </p>
                  )}
                  <div className="flex items-center gap-2">
                    <div className="h-1 min-w-0 flex-1 overflow-hidden rounded-full bg-white/20">
                      <div
                        className="h-full rounded-full bg-white/90 transition-[width] duration-1000 ease-linear"
                        style={{ width: `${progress}%` }}
                      />
                    </div>
                    <span className="shrink-0 font-mono text-[10px] tabular-nums text-white/65">
                      剩余 {formatDuration(remaining)}
                    </span>
                  </div>
                </div>
              )}
              {metaItems.length > 0 && (
                <div className={cn(
                  'flex flex-wrap items-center gap-x-3 gap-y-1 text-[11px]',
                  program && 'mt-2 border-t border-white/10 pt-2',
                )}>
                  {metaItems.map((item) => (
                    <span key={item.label} className="inline-flex items-baseline gap-1 whitespace-nowrap">
                      <span className="text-white/50">{item.label}</span>
                      <span className="font-mono text-white/90">{item.value}</span>
                    </span>
                  ))}
                </div>
              )}
            </div>
          </div>
        )}

        {status === 'idle' && (
          <button
            type="button"
            onClick={onStart}
            className="absolute inset-0 z-10 flex flex-col items-center justify-center gap-3 bg-black/55 text-white transition-colors hover:bg-black/45 focus-visible:outline-none"
            aria-label="开始播放"
          >
            <span className="flex h-16 w-16 items-center justify-center rounded-full bg-white/90 text-black shadow-lg transition-transform hover:scale-105">
              <Play className="ml-1 h-7 w-7" />
            </span>
            <span className="text-sm font-medium">点击开始播放</span>
            <span className="text-xs text-white/65">点击频道或播放按钮开始播出</span>
          </button>
        )}

        {status === 'loading' && !needsPlay && (
          <div className="pointer-events-none absolute inset-0 z-20 flex flex-col items-center justify-center gap-2 bg-black/55 text-white">
            <Loader2 className="h-7 w-7 animate-spin" />
            <span className="text-xs text-white/80">正在连接频道…</span>
          </div>
        )}

        {status !== 'error' && needsPlay && (
          <button
            type="button"
            onClick={handlePlay}
            className="absolute inset-0 z-20 flex flex-col items-center justify-center gap-3 bg-black/55 text-white focus-visible:outline-none"
            aria-label="开始播放"
          >
            <span className="flex h-14 w-14 items-center justify-center rounded-full bg-white/90 text-black shadow-lg transition-transform hover:scale-105">
              <Play className="ml-0.5 h-6 w-6" />
            </span>
            <span className="text-xs text-white/85">点击开始播放</span>
          </button>
        )}

        {status === 'error' && (
          <div className="absolute inset-0 z-20 flex flex-col items-center justify-center gap-3 bg-black/80 px-6 text-center text-white">
            <AlertTriangle className="h-8 w-8 text-amber-400" />
            <div className="max-w-md space-y-1">
              <div className="text-sm font-medium">无法播放该频道</div>
              <p className="text-xs leading-5 text-white/70">{errorMessage}</p>
            </div>
            <Button
              type="button"
              size="sm"
              variant="secondary"
              className="gap-2"
              onClick={retry}
            >
              <RefreshCw className="h-3.5 w-3.5" />
              重试
            </Button>
          </div>
        )}
      </div>
    </section>
  )
}
