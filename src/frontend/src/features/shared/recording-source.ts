export const getRecordingSourceMode = (value: string): 'live' | 'catchup' | null => {
  const url = value.trim()
  if (/^(rtp|udp):\/\//i.test(url)) return 'live'
  if (/^rtsps?:\/\//i.test(url)) return 'catchup'

  try {
    const { protocol } = new URL(url)
    // HTTP(S) 中 /rtp/、/udp/ 是 udpxy 连续 TS，其余按简单 HLS 源处理。
    if (protocol === 'http:' || protocol === 'https:') return 'live'
  } catch {
    return null
  }
  return null
}
