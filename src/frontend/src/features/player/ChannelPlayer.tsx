import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import mpegts from 'mpegts.js'
import { AlertTriangle, Loader2, Maximize2, Minimize2, Pause, Play, RefreshCw, Volume2, VolumeX } from 'lucide-react'
import { toast } from 'sonner'

import { Button } from '@/components/ui/button'
import { cn } from '@/lib/utils'
import type { ChannelConfig, ChannelProbeResult } from '../../types'
import type { CurrentProgramInfo, EpgProgram } from '../epg/types/epg'
import { formatProgramTime, getProgramProgress } from '../epg/lib/schedule'
import ChannelLogo from '../shared/ChannelLogo'
import { formatBytes, formatDuration } from '../shared/format'
import { playbackUrls } from '../shared/m3u-download'
import { useNow } from '../shared/now-context'
import { getRecordingDuration } from '../../services/api'
import { channelPlaybackPath, getPlayerCodecMeta, type RecordingPlaybackInfo, type RuntimeMediaInfo } from './lib.ts'
import { alignRecordingOffset, createRecordingRangeLoader, recordingOffsetForTime } from './recording-loader.ts'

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
  nextProgram?: EpgProgram | null
  signingEnabled: boolean
  autoStart?: boolean
  onStart?: () => void
  playPath?: string
  recording?: RecordingPlaybackInfo | null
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
  nextProgram = null,
  signingEnabled,
  autoStart = true,
  onStart,
  playPath,
  recording = null,
}: ChannelPlayerProps) {
  const videoRef = useRef<HTMLVideoElement>(null)
  const stageRef = useRef<HTMLDivElement>(null)
  const seekPreviewRef = useRef<HTMLCanvasElement>(null)
  const overlayHideTimer = useRef<number | null>(null)
  const controlsActiveRef = useRef(false)
  const panelHoverRef = useRef(false)
  const seekingRef = useRef(false)
  const [reloadKey, setReloadKey] = useState(0)
  const [status, setStatus] = useState<PlaybackStatus>(autoStart ? 'loading' : 'idle')
  const [errorMessage, setErrorMessage] = useState('')
  const [needsPlay, setNeedsPlay] = useState(false)
  const [mediaInfo, setMediaInfo] = useState<RuntimeMediaInfo>()
  const [isFullscreen, setIsFullscreen] = useState(false)
  const [autoMuted, setAutoMuted] = useState(false)
  const [overlayVisible, setOverlayVisible] = useState(false)
  const [volume, setVolume] = useState(1)
  const [muted, setMuted] = useState(false)
  const [isPaused, setIsPaused] = useState(false)
  const [fetchedRecordingDuration, setFetchedRecordingDuration] = useState<number | null>(null)
  const [recordingStartOffset, setRecordingStartOffset] = useState(0)
  const [recordingOffset, setRecordingOffset] = useState(0)
  const [seekStartSeconds, setSeekStartSeconds] = useState(0)
  const [recordingTime, setRecordingTime] = useState(0)
  const [seekDraftSeconds, setSeekDraftSeconds] = useState<number | null>(null)
  const [seekDraftOffset, setSeekDraftOffset] = useState<number | null>(null)
  const [isSeeking, setIsSeeking] = useState(false)
  const [seekPreviewVisible, setSeekPreviewVisible] = useState(false)
  const now = useNow().getTime()
  // 检测档案可能在播放开始后才到达，只用于错误提示与能力预检，不因刷新档案重连播放器。
  const probeRef = useRef(probe)
  const audioUnavailable = !supportsAc3Mse() && (hasAc3Tracks(probe) || autoMuted)
  const recordingFileName = recording?.fileName ?? null
  const recordingFileSize = recording?.fileSizeBytes ?? 0
  const recordingPropDuration = recording?.durationSeconds
  const recordingDuration = recordingPropDuration != null && recordingPropDuration > 0
    ? recordingPropDuration
    : fetchedRecordingDuration
  const isRecording = recording != null

  useEffect(() => {
    probeRef.current = probe
  }, [probe])

  useEffect(() => {
    if (!recordingFileName || (recordingPropDuration != null && recordingPropDuration > 0)) {
      return
    }

    let active = true
    void getRecordingDuration(recordingFileName)
      .then((info) => {
        if (active && info.durationSeconds != null && info.durationSeconds > 0) {
          setFetchedRecordingDuration(info.durationSeconds)
        }
      })
      .catch(() => {})
    return () => {
      active = false
    }
  }, [recordingFileName, recordingPropDuration])

  useEffect(() => {
    const video = videoRef.current
    if (!video) {
      return
    }
    video.volume = volume
    video.muted = muted || volume <= 0.001 || audioUnavailable
  }, [audioUnavailable, channel.id, muted, reloadKey, volume])

  useEffect(() => {
    const video = videoRef.current
    if (!video) {
      return
    }
    const syncPaused = () => setIsPaused(seekingRef.current ? false : video.paused || video.ended)
    syncPaused()
    video.addEventListener('play', syncPaused)
    video.addEventListener('playing', syncPaused)
    video.addEventListener('pause', syncPaused)
    video.addEventListener('ended', syncPaused)
    return () => {
      video.removeEventListener('play', syncPaused)
      video.removeEventListener('playing', syncPaused)
      video.removeEventListener('pause', syncPaused)
      video.removeEventListener('ended', syncPaused)
    }
  }, [channel.id, reloadKey])

  useEffect(() => {
    if (!isRecording) {
      return
    }
    const video = videoRef.current
    if (!video) {
      return
    }
    const syncTime = () => {
      const current = Number.isFinite(video.currentTime) ? video.currentTime : 0
      setRecordingTime(seekStartSeconds + current)
    }
    syncTime()
    video.addEventListener('timeupdate', syncTime)
    video.addEventListener('seeked', syncTime)
    video.addEventListener('loadedmetadata', syncTime)
    return () => {
      video.removeEventListener('timeupdate', syncTime)
      video.removeEventListener('seeked', syncTime)
      video.removeEventListener('loadedmetadata', syncTime)
    }
  }, [channel.id, isRecording, recordingStartOffset, reloadKey, seekStartSeconds])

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
      seekingRef.current = false
      setIsSeeking(false)
      setSeekPreviewVisible(false)
      setStatus('error')
      setErrorMessage(message)
    }

    const handlePlaying = () => {
      if (cancelled) {
        return
      }
      seekingRef.current = false
      setIsSeeking(false)
      setSeekPreviewVisible(false)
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
        if (recordingFileName != null) {
          player = mpegts.createPlayer(
            {
              type: 'mse',
              isLive: false,
              url,
              filesize: Math.max(0, recordingFileSize - recordingStartOffset),
              ...(disableAudio ? { hasAudio: false } : {}),
            },
            {
              enableWorker: false,
              lazyLoad: true,
              lazyLoadMaxDuration: 2,
              lazyLoadRecoverDuration: 0.5,
              autoCleanupSourceBuffer: true,
              customLoader: createRecordingRangeLoader(recordingStartOffset, (offset) => {
                if (!cancelled) {
                  setRecordingOffset(offset)
                }
              }) as never,
            },
          )
        } else {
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
        }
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
  }, [autoMuted, autoStart, channel.id, channel.url, playPath, recordingFileName, recordingFileSize, recordingStartOffset, reloadKey, signingEnabled])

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

  const clearOverlayHideTimer = useCallback(() => {
    if (overlayHideTimer.current != null) {
      window.clearTimeout(overlayHideTimer.current)
      overlayHideTimer.current = null
    }
  }, [])

  const scheduleOverlayHide = useCallback(() => {
    clearOverlayHideTimer()
    if (panelHoverRef.current || controlsActiveRef.current) {
      return
    }
    overlayHideTimer.current = window.setTimeout(() => {
      overlayHideTimer.current = null
      if (!controlsActiveRef.current && !panelHoverRef.current) {
        setOverlayVisible(false)
      }
    }, 2000)
  }, [clearOverlayHideTimer])

  const showOverlay = useCallback(() => {
    setOverlayVisible(true)
    scheduleOverlayHide()
  }, [scheduleOverlayHide])

  const hideOverlay = useCallback(() => {
    clearOverlayHideTimer()
    panelHoverRef.current = false
    controlsActiveRef.current = false
    setOverlayVisible(false)
  }, [clearOverlayHideTimer])

  useEffect(() => {
    if (isFullscreen) {
      scheduleOverlayHide()
    }
  }, [isFullscreen, scheduleOverlayHide])

  useEffect(() => () => clearOverlayHideTimer(), [clearOverlayHideTimer])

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
    seekingRef.current = false
    setIsSeeking(false)
    setSeekPreviewVisible(false)
    setStatus('loading')
    setErrorMessage('')
    setNeedsPlay(false)
    setMediaInfo(undefined)
    setReloadKey((key) => key + 1)
  }, [])

  const togglePlay = useCallback(() => {
    const video = videoRef.current
    if (!video) {
      return
    }
    if (video.paused) {
      handlePlay()
    } else {
      video.pause()
    }
  }, [handlePlay])

  const toggleMute = useCallback(() => {
    if (audioUnavailable) {
      return
    }
    if (muted || volume <= 0.001) {
      setMuted(false)
      if (volume <= 0.001) {
        setVolume(1)
      }
    } else {
      setMuted(true)
    }
  }, [audioUnavailable, muted, volume])

  const handleVolumeChange = useCallback((next: number) => {
    if (audioUnavailable || !Number.isFinite(next)) {
      return
    }
    const clamped = Math.min(1, Math.max(0, next))
    setVolume(clamped)
    if (clamped > 0) {
      setMuted(false)
    }
  }, [audioUnavailable])

  const seekDuration = recordingDuration != null && recordingDuration > 0 ? recordingDuration : 0

  const restartRecordingAt = useCallback((offset: number) => {
    if (!recordingFileName) {
      return
    }
    const aligned = alignRecordingOffset(offset, recordingFileSize)
    const startSeconds = seekDuration > 0 && recordingFileSize > 0
      ? (aligned / recordingFileSize) * seekDuration
      : 0

    // 先把当前帧画到预览层，旧播放器销毁和新流加载期间继续显示旧画面，避免黑屏闪烁。
    const video = videoRef.current
    const canvas = seekPreviewRef.current
    if (video && canvas && video.readyState >= 2 && video.videoWidth > 0 && video.videoHeight > 0) {
      const scale = Math.min(1, 1280 / video.videoWidth)
      canvas.width = Math.max(1, Math.round(video.videoWidth * scale))
      canvas.height = Math.max(1, Math.round(video.videoHeight * scale))
      const context = canvas.getContext('2d')
      if (context) {
        try {
          context.drawImage(video, 0, 0, canvas.width, canvas.height)
          setSeekPreviewVisible(true)
        } catch {
          // 个别浏览器可能限制从 MSE 视频抓帧，失败时保持原有行为。
        }
      }
    }

    seekingRef.current = true
    setIsSeeking(true)
    setSeekDraftSeconds(null)
    setSeekDraftOffset(null)
    setRecordingStartOffset(aligned)
    setRecordingOffset(aligned)
    setSeekStartSeconds(startSeconds)
    setRecordingTime(startSeconds)
    setErrorMessage('')
    setNeedsPlay(false)
    setReloadKey((key) => key + 1)
  }, [recordingFileName, recordingFileSize, seekDuration])

  const seekRecordingToTime = useCallback((seconds: number) => {
    if (!recordingFileName || seekDuration <= 0) {
      return
    }
    const clamped = Math.min(seekDuration, Math.max(0, seconds))
    restartRecordingAt(recordingOffsetForTime(clamped, seekDuration, recordingFileSize))
  }, [recordingFileName, recordingFileSize, restartRecordingAt, seekDuration])

  const seekRecordingToOffset = useCallback((offset: number) => {
    if (!recordingFileName) {
      return
    }
    restartRecordingAt(offset)
  }, [recordingFileName, restartRecordingAt])

  const commitRecordingSeek = useCallback(() => {
    if (seekDraftSeconds != null) {
      seekRecordingToTime(seekDraftSeconds)
    } else if (seekDraftOffset != null) {
      seekRecordingToOffset(seekDraftOffset)
    }
  }, [seekDraftOffset, seekDraftSeconds, seekRecordingToOffset, seekRecordingToTime])

  const handleRecordingSeekChange = useCallback((value: number) => {
    if (!Number.isFinite(value)) {
      return
    }
    if (seekDuration > 0) {
      setSeekDraftSeconds(value)
    } else {
      setSeekDraftOffset(value)
    }
  }, [seekDuration])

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
  const subtitle = isRecording
    ? `录像 · ${formatBytes(recordingFileSize)}`
    : [channel.group?.trim(), protocol].filter(Boolean).join(' · ')
  const audioNotice = audioUnavailable
    ? '当前浏览器不支持 AC-3 音轨解码，将无声播放；请改用其他浏览器或外部播放器。'
    : null
  const effectivelyMuted = muted || volume <= 0.001 || audioUnavailable
  const panelAvailable = status === 'idle' || (status === 'playing' && !needsPlay)
  const showInfoBlock = panelAvailable
  const renderControls = status === 'playing' && !needsPlay
  const showControls = overlayVisible && renderControls
  const hasEpgInfo = Boolean(program || nextProgram)
  const showPanel = panelAvailable && (status === 'idle' || overlayVisible)
  const seekMax = seekDuration > 0
    ? seekDuration
    : Math.max(0, recordingFileSize - 188)
  const displaySeekValue = seekDuration > 0
    ? Math.min(seekDuration, Math.max(0, seekDraftSeconds ?? recordingTime))
    : Math.min(recordingFileSize, Math.max(0, seekDraftOffset ?? recordingOffset))
  const seekLabel = seekDuration > 0
    ? `${formatDuration(displaySeekValue * 1000)} / ${formatDuration(seekDuration * 1000)}`
    : `${formatBytes(displaySeekValue)} / ${formatBytes(recordingFileSize)}`

  return (
    <section className="flex min-h-0 flex-1 flex-col">
      <div
        ref={stageRef}
        className={cn(
          'relative flex min-h-0 flex-1 items-center justify-center overflow-hidden bg-black',
          isFullscreen ? 'h-full w-full' : 'rounded-xl border border-border/70 shadow-sm',
          isFullscreen && !overlayVisible && 'cursor-none',
        )}
        onMouseEnter={showOverlay}
        onMouseMove={showOverlay}
        onMouseLeave={hideOverlay}
      >
        <video
          key={`${channel.id}:${reloadKey}:${autoMuted ? 'muted' : 'default'}`}
          ref={videoRef}
          className="h-full w-full bg-black object-contain"
          controls={false}
          autoPlay={autoStart}
          playsInline
          preload="auto"
          aria-label={`${channel.name} ${isRecording ? '录像播放器' : '直播播放器'}`}
          onPointerUp={(event) => {
            if (event.pointerType === 'touch' && status === 'playing' && !isPaused) {
              if (overlayVisible) {
                hideOverlay()
              } else {
                showOverlay()
              }
            }
          }}
        />
        <canvas
          ref={seekPreviewRef}
          aria-hidden="true"
          className={cn(
            'pointer-events-none absolute inset-0 z-10 h-full w-full bg-black object-contain',
            seekPreviewVisible
              ? 'opacity-100'
              : 'opacity-0 transition-opacity duration-150 ease-out',
          )}
        />

        <div
          className={cn(
            'pointer-events-none absolute inset-x-0 bottom-0 z-30 bg-gradient-to-t from-black/90 via-black/55 to-transparent px-3 pb-5 pt-12 text-white transition-[opacity,transform] duration-200 ease-out sm:px-4 sm:pb-6',
            showPanel ? 'translate-y-0 opacity-100' : 'translate-y-3 opacity-0',
          )}
          aria-hidden={!showPanel}
          inert={!showPanel}
        >
          <div
            className={cn(
              'mx-auto w-full max-w-4xl rounded-xl border border-white/10 bg-black/60 px-3 py-2 shadow-lg backdrop-blur-md sm:px-4 sm:py-2.5',
              showPanel && showControls ? 'pointer-events-auto' : 'pointer-events-none',
            )}
            onMouseEnter={() => {
              panelHoverRef.current = true
              clearOverlayHideTimer()
            }}
            onMouseMove={() => {
              panelHoverRef.current = true
              clearOverlayHideTimer()
            }}
            onMouseLeave={() => {
              panelHoverRef.current = false
              scheduleOverlayHide()
            }}
          >
            {showInfoBlock && (
              <div className="flex flex-col gap-2 sm:flex-row sm:items-start sm:gap-4">
                <div className="flex min-w-0 shrink-0 items-center gap-2 sm:w-1/3">
                  <span className="dark inline-flex shrink-0 items-center justify-center rounded-md border border-white/10 bg-black/35 p-1">
                    <ChannelLogo name={channel.name} className="h-6 w-10" fallbackClassName="text-[10px]" />
                  </span>
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-1.5">
                      <span className="truncate text-sm font-semibold" title={channel.name}>
                        {channel.name}
                      </span>
                      {status === 'playing' && (
                        <span className="inline-flex shrink-0 items-center gap-1 rounded bg-red-500/90 px-1.5 py-0.5 text-[10px] font-semibold leading-none text-white">
                          <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-white" />
                          {isRecording ? '回放' : '直播'}
                        </span>
                      )}
                    </div>
                    {subtitle && <span className="block truncate text-[11px] text-white/60">{subtitle}</span>}
                  </div>
                </div>

                {hasEpgInfo && (
                  <div className="min-w-0 flex-1 space-y-1.5 border-t border-white/10 pt-2 sm:border-l sm:border-t-0 sm:border-white/10 sm:pl-4 sm:pt-0">
                    <>
                        {program && (
                          <div className="space-y-1">
                            <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
                              <span className="inline-flex shrink-0 items-center gap-1 rounded bg-red-500/85 px-1.5 py-0.5 text-[10px] font-semibold leading-none text-white">
                                <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-white" />
                                正在播出
                              </span>
                              <span
                                className="min-w-0 flex-1 truncate text-sm font-semibold"
                                title={program.program.description
                                  ? `${program.program.title} · ${program.program.description}`
                                  : program.program.title}
                              >
                                {program.program.title}
                              </span>
                              <span className="shrink-0 font-mono text-[11px] text-white/65">
                                {formatProgramTime(program.startTime)}–{formatProgramTime(program.endTime)}
                              </span>
                            </div>
                            <div className="flex flex-wrap items-center gap-x-2 gap-y-1 text-[11px] text-white/50">
                              <span className="inline-flex shrink-0 items-center gap-1.5">
                                <span className="h-0.5 w-12 overflow-hidden rounded-full bg-white/15" aria-hidden="true">
                                  <span
                                    className="block h-full rounded-full bg-white/55 transition-[width] duration-1000 ease-linear"
                                    style={{ width: `${progress}%` }}
                                  />
                                </span>
                                <span className="font-mono text-[10px] tabular-nums text-white/50">
                                  剩余 {formatDuration(remaining)}
                                </span>
                              </span>
                              {nextProgram && (
                                <>
                                  <span className="hidden shrink-0 text-white/20 sm:inline">·</span>
                                  <span className="inline-flex min-w-0 items-center gap-1.5">
                                    <span className="shrink-0 rounded border border-white/10 px-1.5 py-0.5 text-[10px] leading-none text-white/50">
                                      下一节目
                                    </span>
                                    <span className="min-w-0 truncate text-white/70" title={nextProgram.title}>
                                      {nextProgram.title}
                                    </span>
                                    <span className="shrink-0 font-mono text-[10px] text-white/45">
                                      {formatProgramTime(nextProgram.startTime)}–{formatProgramTime(nextProgram.endTime)}
                                    </span>
                                  </span>
                                </>
                              )}
                            </div>
                          </div>
                        )}
                    </>
                  </div>
                )}
              </div>
            )}

            {showInfoBlock && (metaItems.length > 0 || audioNotice) && (
              <div className="mt-2 flex flex-wrap items-center gap-x-3 gap-y-1 border-t border-white/10 pt-2 text-[11px]">
                {metaItems.map((item) => (
                  <span key={item.label} className="inline-flex items-baseline gap-1 whitespace-nowrap">
                    <span className="text-white/40">{item.label}</span>
                    <span className="font-mono text-white/80">{item.value}</span>
                  </span>
                ))}
                {audioNotice && (
                  <span
                    className="inline-flex items-center gap-1 whitespace-nowrap text-amber-300/90"
                    title={audioNotice}
                  >
                    <AlertTriangle className="h-3 w-3 shrink-0" />
                    AC-3 无声播放
                  </span>
                )}
              </div>
            )}

            {renderControls && (
              <div
                className="mt-2 space-y-2 border-t border-white/10 pt-2"
                onPointerDown={() => {
                  controlsActiveRef.current = true
                  clearOverlayHideTimer()
                }}
                onPointerUp={() => {
                  controlsActiveRef.current = false
                  scheduleOverlayHide()
                }}
                onPointerCancel={() => {
                  controlsActiveRef.current = false
                  scheduleOverlayHide()
                }}
              >
                {isRecording && (
                  <div className="flex items-center gap-2">
                    <input
                      type="range"
                      min={0}
                      max={seekMax}
                      step={seekDuration > 0 ? 0.1 : 1}
                      value={displaySeekValue}
                      onChange={(event) => handleRecordingSeekChange(Number(event.target.value))}
                      onPointerUp={commitRecordingSeek}
                      onKeyUp={commitRecordingSeek}
                      onBlur={commitRecordingSeek}
                      disabled={seekMax <= 0}
                      className="h-1 min-w-0 flex-1 cursor-pointer accent-white disabled:cursor-not-allowed disabled:opacity-40"
                      aria-label={seekDuration > 0 ? '播放进度' : '文件位置'}
                      aria-valuetext={seekLabel}
                      title={seekDuration > 0 ? '拖动跳转到指定时间' : '拖动按文件字节偏移跳转'}
                    />
                    {isSeeking && (
                      <span className="inline-flex shrink-0 items-center gap-1 text-[10px] text-white/60" role="status">
                        <Loader2 className="h-3 w-3 animate-spin" />
                        跳转中
                      </span>
                    )}
                    <span className="shrink-0 font-mono text-[10px] tabular-nums text-white/75">{seekLabel}</span>
                  </div>
                )}
                <div className="flex items-center justify-between gap-3">
                  <div className="flex items-center gap-2">
                    <button
                      type="button"
                      onClick={togglePlay}
                      className="inline-flex h-8 w-8 items-center justify-center rounded-md border border-white/10 bg-black/40 text-white/85 backdrop-blur-sm transition-colors hover:bg-black/65 hover:text-white focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-white/60"
                      title={isPaused ? '播放' : '暂停'}
                      aria-label={isPaused ? '播放' : '暂停'}
                    >
                      {isPaused ? <Play className="ml-0.5 h-4 w-4" /> : <Pause className="h-4 w-4" />}
                    </button>
                    <div className="flex items-center gap-1.5 rounded-md border border-white/10 bg-black/40 px-2 py-1 backdrop-blur-sm">
                      <button
                        type="button"
                        onClick={toggleMute}
                        disabled={audioUnavailable}
                        className="inline-flex h-6 w-6 items-center justify-center rounded text-white/85 transition-colors hover:bg-white/15 hover:text-white focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-white/60 disabled:cursor-not-allowed disabled:opacity-40"
                        title={audioUnavailable ? '当前音轨无法在浏览器中播放' : effectivelyMuted ? '取消静音' : '静音'}
                        aria-label={audioUnavailable ? '音频不可用' : effectivelyMuted ? '取消静音' : '静音'}
                      >
                        {effectivelyMuted ? <VolumeX className="h-4 w-4" /> : <Volume2 className="h-4 w-4" />}
                      </button>
                      <input
                        type="range"
                        min={0}
                        max={1}
                        step={0.01}
                        value={volume}
                        onChange={(event) => handleVolumeChange(Number(event.target.value))}
                        disabled={audioUnavailable}
                        className="h-1 w-16 cursor-pointer accent-white disabled:cursor-not-allowed disabled:opacity-40 sm:w-24"
                        aria-label="音量"
                        title={`音量 ${Math.round(volume * 100)}%`}
                      />
                    </div>
                  </div>
                  <div className="ml-auto flex items-center gap-1.5">
                    <button
                      type="button"
                      onClick={retry}
                      className="inline-flex h-8 w-8 items-center justify-center rounded-md border border-white/10 bg-black/40 text-white/85 backdrop-blur-sm transition-colors hover:bg-black/65 hover:text-white focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-white/60"
                      title="重新连接"
                      aria-label="重新连接"
                    >
                      <RefreshCw className="h-4 w-4" />
                    </button>
                    <button
                      type="button"
                      onClick={() => void toggleFullscreen()}
                      className="inline-flex h-8 w-8 items-center justify-center rounded-md border border-white/10 bg-black/40 text-white/85 backdrop-blur-sm transition-colors hover:bg-black/65 hover:text-white focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-white/60"
                      title={isFullscreen ? '退出全屏' : '全屏'}
                      aria-label={isFullscreen ? '退出全屏' : '全屏'}
                    >
                      {isFullscreen ? <Minimize2 className="h-4 w-4" /> : <Maximize2 className="h-4 w-4" />}
                    </button>
                  </div>
                </div>
              </div>
            )}
          </div>
        </div>
        {status === 'playing' && isPaused && !needsPlay && (
          <button
            type="button"
            onClick={handlePlay}
            className="absolute inset-0 z-20 flex items-center justify-center bg-black/25 text-white transition-colors hover:bg-black/35 focus-visible:outline-none"
            aria-label="继续播放"
          >
            <span className="flex h-16 w-16 items-center justify-center rounded-full bg-white/90 text-black shadow-lg transition-transform hover:scale-105">
              <Play className="ml-1 h-7 w-7" />
            </span>
          </button>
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
            <span className="text-xs text-white/65">{isRecording ? '点击播放按钮开始播放录像' : '点击频道或播放按钮开始播出'}</span>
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
