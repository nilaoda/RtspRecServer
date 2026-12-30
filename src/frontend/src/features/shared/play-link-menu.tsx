import { useRef, useState } from 'react'
import copy from 'copy-to-clipboard'
import { Copy, ExternalLink, ListVideo, MonitorPlay, Play, Settings2 } from 'lucide-react'
import { toast } from 'sonner'

import { useAppContext } from '../../app/context'
import ChannelPlayer from '../player/ChannelPlayer'
import type { RecordingPlaybackInfo } from '../player/lib.ts'
import { downloadM3u, playbackUrls } from './m3u-download'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuSub,
  DropdownMenuSubContent,
  DropdownMenuSubTrigger,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { Input } from '@/components/ui/input'
import { cn } from '@/lib/utils'

const CUSTOM_PLAYER_KEY = 'rtsp_player_url_template'
const RECENT_PLAYERS_KEY = 'rtsp_play_recent_players'
const MAX_RECENT_PLAYERS = 2

type PlayerId = 'iina' | 'infuse' | 'vlc' | 'nplayer' | 'potplayer' | 'mpv'

type PlayerDefinition = {
  id: PlayerId
  label: string
  buildScheme: (absoluteUrl: string) => string | null
}

const PLAYERS: PlayerDefinition[] = [
  {
    id: 'iina',
    label: 'IINA（macOS）',
    buildScheme: (url) => `iina://weblink?url=${encodeURIComponent(url)}`,
  },
  {
    id: 'infuse',
    label: 'Infuse（iOS/macOS）',
    buildScheme: (url) => `infuse://x-callback-url/play?url=${encodeURIComponent(url)}`,
  },
  {
    id: 'vlc',
    label: 'VLC（iOS）',
    buildScheme: (url) => `vlc-x-callback://x-callback-url/stream?url=${encodeURIComponent(url)}`,
  },
  {
    id: 'nplayer',
    label: 'nPlayer（iOS）',
    buildScheme: (url) =>
      /^https?:\/\//i.test(url)
        ? url.replace(/^http:\/\//i, 'nplayer-http://').replace(/^https:\/\//i, 'nplayer-https://')
        : null,
  },
  {
    id: 'potplayer',
    label: 'PotPlayer（Windows）',
    // PotPlayer 的自定义协议直接拼接原始地址，不能整体 encode，否则 :// 会变成 %3A%2F%2F
    buildScheme: (url) => `potplayer://${url}`,
  },
  {
    id: 'mpv',
    label: 'mpv（桌面）',
    buildScheme: (url) => `mpv://${encodeURIComponent(url)}`,
  },
]

const DEFAULT_RECENT_PLAYER: PlayerId = 'iina'

const PLAYER_BY_ID = new Map(PLAYERS.map((player) => [player.id, player]))

const PLAYER_PRESETS: { label: string; template: string }[] = [
  { label: 'PotPlayer', template: 'potplayer://{rawUrl}' },
  { label: 'mpv', template: 'mpv://{url}' },
  { label: 'VLC（iOS）', template: 'vlc-x-callback://x-callback-url/stream?url={url}' },
  { label: 'Infuse', template: 'infuse://x-callback-url/play?url={url}' },
  { label: 'IINA', template: 'iina://weblink?url={url}' },
]

const readRecentPlayerIds = (): PlayerId[] => {
  try {
    const raw = window.localStorage.getItem(RECENT_PLAYERS_KEY)
    if (raw) {
      const parsed: unknown = JSON.parse(raw)
      if (Array.isArray(parsed)) {
        const ids = parsed.filter(
          (id): id is PlayerId => typeof id === 'string' && PLAYER_BY_ID.has(id as PlayerId),
        )
        const unique = [...new Set<PlayerId>(ids)].slice(0, MAX_RECENT_PLAYERS)
        if (unique.length > 0) {
          return unique
        }
      }
    }
  } catch {
    // 忽略损坏的本地存储
  }
  return [DEFAULT_RECENT_PLAYER]
}

const readCustomTemplate = () => {
  try {
    return window.localStorage.getItem(CUSTOM_PLAYER_KEY) ?? ''
  } catch {
    return ''
  }
}

const openScheme = (schemeUrl: string) => {
  const anchor = document.createElement('a')
  anchor.href = schemeUrl
  anchor.rel = 'noreferrer'
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
}

const applyTemplate = (template: string, absoluteUrl: string) =>
  template
    .replaceAll('{url}', encodeURIComponent(absoluteUrl))
    .replaceAll('{rawUrl}', absoluteUrl)

export default function PlayLinkMenu({
  path,
  name,
  withLabel = false,
  disabled = false,
  className,
  recordingInfo = null,
}: {
  path: string
  name: string
  withLabel?: boolean
  disabled?: boolean
  className?: string
  recordingInfo?: RecordingPlaybackInfo | null
}) {
  const { appConfig, channels, channelProfiles, recordings } = useAppContext()
  const [customTemplate, setCustomTemplate] = useState(readCustomTemplate)
  const [recentPlayerIds, setRecentPlayerIds] = useState<PlayerId[]>(readRecentPlayerIds)
  const [customOpen, setCustomOpen] = useState(false)
  const [previewOpen, setPreviewOpen] = useState(false)
  const [templateDraft, setTemplateDraft] = useState('')
  const [copyFallback, setCopyFallback] = useState<string | null>(null)

  const previewChannelMatch = /^\/api\/channels\/(\d+)\/play\.ts(?:$|\?)/.exec(path)
  const previewChannelId = previewChannelMatch ? Number(previewChannelMatch[1]) : null
  const previewChannel = previewChannelId === null
    ? null
    : channels.find((channel) => channel.id === previewChannelId) ?? {
        id: previewChannelId,
        name,
        url: path,
      }

  const previewRecordingMatch = /^\/api\/recordings\/play\/([^/?#]+)$/.exec(path)
  let previewRecordingName: string | null = null
  if (previewRecordingMatch) {
    try {
      previewRecordingName = decodeURIComponent(previewRecordingMatch[1])
    } catch {
      previewRecordingName = null
    }
  }
  const previewRecording: RecordingPlaybackInfo | null = recordingInfo ?? (previewRecordingName
    ? (() => {
        const record = recordings.find((item) => item.fileName === previewRecordingName)
        return record
          ? {
              fileName: record.fileName,
              fileSizeBytes: record.fileSizeBytes,
              durationSeconds: record.recordedDurationSeconds,
            }
          : null
      })()
    : null)

  const pendingLink = useRef<{ path: string; urls: Promise<string[]> } | null>(null)

  // 打开菜单时预取签名，点击播放器时可直接使用，减少移动端唤起外部应用的延迟。
  const getPlaybackUrl = async () => {
    const pending = pendingLink.current
    const urls = pending?.path === path ? pending.urls : playbackUrls([path], appConfig?.useAuth !== false)
    return (await urls)[0]
  }

  const recentPlayers = recentPlayerIds
    .map((id) => PLAYER_BY_ID.get(id))
    .filter((player): player is PlayerDefinition => player != null)

  const rememberPlayer = (id: PlayerId) => {
    const next = [id, ...recentPlayerIds.filter((item) => item !== id)].slice(0, MAX_RECENT_PLAYERS)
    setRecentPlayerIds(next)
    try {
      window.localStorage.setItem(RECENT_PLAYERS_KEY, JSON.stringify(next))
    } catch {
      // 忽略本地存储失败
    }
  }

  const openPlayer = async (player: PlayerDefinition) => {
    const url = await getPlaybackUrl()
    if (!url) return
    const scheme = player.buildScheme(url)
    if (!scheme) {
      return
    }
    rememberPlayer(player.id)
    openScheme(scheme)
  }

  const handleCopy = async () => {
    const url = await getPlaybackUrl()
    if (!url) return
    const ok = await copy(url)
    if (ok) {
      toast.success('播放链接已复制')
      return
    }

    setCopyFallback(url)
    toast.error('自动复制失败，请手动复制链接')
  }

  const retryCopy = async () => {
    if (!copyFallback) {
      return
    }
    const ok = await copy(copyFallback)
    if (ok) {
      toast.success('播放链接已复制')
      setCopyFallback(null)
    } else {
      toast.error('仍无法自动复制，请长按或全选链接复制')
    }
  }

  const handleM3u = async () => {
    const url = await getPlaybackUrl()
    if (!url) return
    downloadM3u(name, [{ name, url }])
    toast.success('已生成 .m3u 播放列表')
  }

  const handleOpenCustom = async () => {
    const url = await getPlaybackUrl()
    if (url) openScheme(applyTemplate(customTemplate, url))
  }

  const openCustomDialog = () => {
    setTemplateDraft(customTemplate)
    setCustomOpen(true)
  }

  const saveCustomTemplate = () => {
    const value = templateDraft.trim()
    if (!value.includes('{url}') && !value.includes('{rawUrl}')) {
      toast.error('模板必须包含 {url} 或 {rawUrl}')
      return
    }

    try {
      window.localStorage.setItem(CUSTOM_PLAYER_KEY, value)
    } catch {
      toast.error('保存失败，浏览器不允许本地存储')
      return
    }

    setCustomTemplate(value)
    setCustomOpen(false)
    toast.success('自定义播放器已保存')
  }

  const clearCustomTemplate = () => {
    try {
      window.localStorage.removeItem(CUSTOM_PLAYER_KEY)
    } catch {
      // 忽略
    }
    setCustomTemplate('')
    setCustomOpen(false)
    toast.success('已清除自定义播放器')
  }

  return (
    <>
      <DropdownMenu
        onOpenChange={(open) => {
          if (open) {
            pendingLink.current = { path, urls: playbackUrls([path], appConfig?.useAuth !== false) }
            // 其他行/其他标签页可能刚修改过，打开时重新读取保持一致
            setCustomTemplate(readCustomTemplate())
            setRecentPlayerIds(readRecentPlayerIds())
          }
        }}
      >
        <DropdownMenuTrigger asChild>
          <Button
            variant="ghost"
            size={withLabel ? 'sm' : 'icon'}
            className={cn(!withLabel && 'h-8 w-8', className)}
            disabled={disabled}
            aria-label="播放/串流"
            title="播放/串流"
          >
            <Play className="h-4 w-4" />
            {withLabel && <span className="ml-1.5">播放</span>}
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end" className="w-56">
          <DropdownMenuItem onSelect={() => void handleCopy()}>
            <Copy className="mr-2 h-4 w-4" />
            复制播放链接
          </DropdownMenuItem>
          <DropdownMenuItem onSelect={handleM3u}>
            <ListVideo className="mr-2 h-4 w-4" />
            下载 .m3u 播放列表
          </DropdownMenuItem>
          {(previewChannel || previewRecording) && (
            <DropdownMenuItem onSelect={() => setPreviewOpen(true)}>
              <MonitorPlay className="mr-2 h-4 w-4" />
              {previewRecording ? '内置播放器播放' : '内置播放器预览'}
            </DropdownMenuItem>
          )}

          <DropdownMenuSeparator />
          {recentPlayers.map((player) => (
            <DropdownMenuItem key={player.id} onSelect={() => openPlayer(player)}>
              <Play className="mr-2 h-4 w-4" />
              {player.label}
            </DropdownMenuItem>
          ))}
          <DropdownMenuSub>
            <DropdownMenuSubTrigger>
              <ExternalLink className="mr-2 h-4 w-4" />
              其他播放器
            </DropdownMenuSubTrigger>
            <DropdownMenuSubContent className="w-56">
              {PLAYERS.map((player) => (
                <DropdownMenuItem key={player.id} onSelect={() => openPlayer(player)}>
                  {player.label}
                </DropdownMenuItem>
              ))}
              <DropdownMenuSeparator />
              <DropdownMenuLabel className="px-2 py-1 text-[11px] font-normal leading-4 text-muted-foreground">
                PotPlayer / mpv 需先注册 URL 协议
              </DropdownMenuLabel>
            </DropdownMenuSubContent>
          </DropdownMenuSub>

          {customTemplate && (
            <DropdownMenuItem onSelect={handleOpenCustom}>
              <ExternalLink className="mr-2 h-4 w-4" />
              用自定义播放器打开
            </DropdownMenuItem>
          )}

          <DropdownMenuSeparator />
          <DropdownMenuItem onSelect={openCustomDialog}>
            <Settings2 className="mr-2 h-4 w-4" />
            自定义播放器…
          </DropdownMenuItem>
          {appConfig?.useAuth && (
            <div className="px-2 py-1.5 text-[11px] leading-4 text-muted-foreground">
              播放链接已含授权，持有链接即可播放此内容。
            </div>
          )}
        </DropdownMenuContent>
      </DropdownMenu>

      {(previewChannel || previewRecording) && (
        <Dialog open={previewOpen} onOpenChange={setPreviewOpen}>
          <DialogContent
            data-player-preview-dialog
            className="grid-cols-1 max-h-[calc(100dvh-1.5rem)] max-w-[calc(100vw-1.5rem)] gap-3 overflow-y-auto overflow-x-hidden p-3 sm:max-w-[min(1180px,calc(100vw-2rem))] sm:p-5"
          >
            <DialogHeader className="min-w-0 pr-6">
              <DialogTitle className="flex items-center gap-2 text-base">
                <MonitorPlay className="h-4 w-4" />
                内置播放器预览
              </DialogTitle>
              <DialogDescription className="min-w-0 truncate">
                {previewChannel ? previewChannel.name : previewRecording?.fileName}
              </DialogDescription>
            </DialogHeader>
            {previewOpen && (
              <div data-player-preview-body className="flex aspect-video max-h-[calc(100dvh-9rem)] w-full min-w-0">
                {previewChannel ? (
                  <ChannelPlayer
                    key={previewChannel.id}
                    channel={previewChannel}
                    playPath={path}
                    probe={channelProfiles[previewChannel.id]}
                    program={null}
                    signingEnabled={appConfig?.useAuth === true}
                  />
                ) : previewRecording ? (
                  <ChannelPlayer
                    key={previewRecording.fileName}
                    channel={{
                      id: -1,
                      name: previewRecording.fileName,
                      url: path,
                      group: '录像',
                    }}
                    playPath={path}
                    recording={previewRecording}
                    program={null}
                    signingEnabled={appConfig?.useAuth === true}
                  />
                ) : null}
              </div>
            )}
          </DialogContent>
        </Dialog>
      )}

      <Dialog open={copyFallback !== null} onOpenChange={(open) => { if (!open) setCopyFallback(null) }}>
        <DialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[480px]">
          <DialogHeader>
            <DialogTitle>复制播放链接</DialogTitle>
            <DialogDescription>
              长按或全选下面的链接可手动复制；也可以点击“复制”按钮再试一次。
            </DialogDescription>
          </DialogHeader>
          <textarea
            readOnly
            rows={3}
            value={copyFallback ?? ''}
            onFocus={(event) => event.currentTarget.select()}
            onClick={(event) => event.currentTarget.select()}
            className="flex min-h-[76px] w-full resize-none rounded-md border border-input bg-background px-3 py-2 font-mono text-xs ring-offset-background focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
          />
          <DialogFooter className="gap-2 sm:gap-0">
            <Button type="button" variant="outline" onClick={() => setCopyFallback(null)}>
              关闭
            </Button>
            <Button type="button" onClick={() => void retryCopy()}>
              复制
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      <Dialog open={customOpen} onOpenChange={setCustomOpen}>
        <DialogContent className="max-w-[calc(100vw-2rem)] sm:max-w-[440px]">
          <DialogHeader>
            <DialogTitle>自定义播放器</DialogTitle>
            <DialogDescription>
              填写播放器的 URL Scheme 模板，<code className="font-mono">{'{url}'}</code> 会替换为编码后的播放地址，
              <code className="font-mono">{'{rawUrl}'}</code> 为未编码地址。PotPlayer 这类直接拼接地址的播放器请用
              <code className="font-mono">{'{rawUrl}'}</code>，示例：<code className="font-mono">potplayer://{'{rawUrl}'}</code>。
            </DialogDescription>
          </DialogHeader>
          <Input
            value={templateDraft}
            onChange={(event) => setTemplateDraft(event.target.value)}
            placeholder="potplayer://{rawUrl}"
            autoComplete="off"
          />
          <div className="flex flex-wrap gap-1.5">
            {PLAYER_PRESETS.map((preset) => (
              <button
                key={preset.label}
                type="button"
                onClick={() => setTemplateDraft(preset.template)}
                className="h-6 rounded border bg-background px-1.5 text-[11px] text-muted-foreground transition-colors hover:bg-muted"
              >
                {preset.label}
              </button>
            ))}
          </div>
          <p className="text-[11px] leading-4 text-muted-foreground">
            PotPlayer、mpv 等桌面播放器需要先安装并注册 URL 协议（如 PotPlayer 协议助手、mpv-handler）才能被浏览器调起。
          </p>
          <DialogFooter className="gap-2 sm:gap-0">
            {customTemplate && (
              <Button type="button" variant="outline" onClick={clearCustomTemplate}>
                清除
              </Button>
            )}
            <Button type="button" onClick={saveCustomTemplate}>
              保存
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </>
  )
}