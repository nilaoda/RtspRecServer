import { signPlaybackLinks } from '../../services/api'

type PlaylistEntry = { name: string; url: string; group?: string | null }

export const playbackUrls = async (paths: string[], useAuth: boolean) => {
  try {
    const links = useAuth ? await signPlaybackLinks(paths) : paths
    return links.map(path => new URL(path, window.location.origin).href)
  } catch {
    // API 层已提示错误，避免在认证开启时导出无法播放的裸地址。
    return []
  }
}

const singleLine = (value: string) => value.replace(/[\r\n]+/g, ' ').trim()

export const downloadM3u = (name: string, entries: readonly PlaylistEntry[]) => {
  const fileName = name.replace(/\.ts$/i, '').replace(/[\\/:*?"<>|]/g, '_').trim() || 'play'
  const lines = ['#EXTM3U']
  for (const entry of entries) {
    const group = entry.group && singleLine(entry.group).replaceAll('"', "'")
    const attributes = group ? ` group-title="${group}"` : ''
    lines.push(`#EXTINF:-1${attributes},${singleLine(entry.name) || '频道'}`, entry.url)
  }

  const blob = new Blob([`${lines.join('\n')}\n`], { type: 'audio/x-mpegurl;charset=utf-8' })
  const objectUrl = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = objectUrl
  anchor.download = `${fileName}.m3u`
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(objectUrl), 1000)
}
