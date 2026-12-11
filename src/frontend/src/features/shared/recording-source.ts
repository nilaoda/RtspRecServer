export const isRtspSource = (value: string): boolean => /^rtsp:\/\//i.test(value.trim())

export const isHuaweiRtspSource = (value: string): boolean =>
  isRtspSource(value) && /\/(pltv|tvod)\//i.test(value)

export const isDefinitelyLiveOnlySource = (value: string): boolean => {
  const url = value.trim()
  if (/^(rtp|udp):\/\//i.test(url)) return true

  try {
    const { protocol, pathname } = new URL(url)
    return (protocol === 'http:' || protocol === 'https:') && /\/(rtp|udp)\//i.test(pathname)
  } catch {
    return false
  }
}

export const getRecordingSourceMode = (value: string): 'live' | 'catchup' | null => {
  const url = value.trim()
  if (/^(rtp|udp):\/\//i.test(url)) return 'live'
  if (/^rtsps?:\/\//i.test(url)) return 'catchup'

  try {
    const { protocol, searchParams } = new URL(url)
    // HTTP(S) 中 /rtp/、/udp/ 是 udpxy 连续 TS，其余按 HLS 源处理。
    if (protocol === 'http:' || protocol === 'https:') {
      if (searchParams.has('starttime') || searchParams.has('endtime') || searchParams.has('playseek')) {
        return 'catchup'
      }
      return 'live'
    }
  } catch {
    return null
  }
  return null
}

/** HTTP(S) 非 udpxy 地址；这类 HLS 源通常也支持 starttime/endtime 时移。 */
export const isHlsSource = (value: string): boolean => {
  try {
    const { protocol, pathname } = new URL(value.trim())
    return (protocol === 'http:' || protocol === 'https:') && !/\/(rtp|udp)\//i.test(pathname)
  } catch {
    return false
  }
}
