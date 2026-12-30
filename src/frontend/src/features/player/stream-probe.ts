const TS_PACKET_SIZE = 188
const MAX_CAPTURE_BYTES = 512
const INITIAL_PROBE_BYTES = 4 * 1024 * 1024
const DEFAULT_MAX_BYTES = 16 * 1024 * 1024
const DEFAULT_TIMEOUT_MS = 4000

export type ParsedVideoHeader = {
  width: number
  height: number
  progressive: boolean | null
}

export type StreamVideoInfo = ParsedVideoHeader & {
  scan: 'p' | 'i' | null
  interlaced: boolean | null
}

type ScannerCodec = 'h264' | 'hevc' | 'mpeg2' | 'mpeg1' | 'avs' | 'avs2' | 'avs3'

function normalizeVideoCodec(codec?: string | null): ScannerCodec | null {
  const key = (codec ?? '').trim().toLowerCase()
  if (key === 'h264' || key === 'avc' || key === 'avc1') return 'h264'
  if (key === 'hevc' || key === 'h265') return 'hevc'
  if (key === 'mpeg2video' || key === 'mpeg2') return 'mpeg2'
  if (key === 'mpeg1video' || key === 'mpeg1') return 'mpeg1'
  if (key === 'avs+' || key === 'avsplus') return 'avs'
  if (key === 'avs2') return 'avs2'
  if (key === 'avs3') return 'avs3'
  return null
}

class BitReader {
  private readonly data: Uint8Array
  private readonly bitLength: number
  private bitPosition = 0

  constructor(data: Uint8Array) {
    this.data = data
    this.bitLength = data.length * 8
  }

  readBit(): boolean | null {
    if (this.bitPosition >= this.bitLength) return null
    const value = ((this.data[this.bitPosition >> 3] >> (7 - (this.bitPosition & 7))) & 1) !== 0
    this.bitPosition++
    return value
  }

  readBits(count: number): number | null {
    if (count < 0 || count > 32 || this.bitPosition + count > this.bitLength) return null
    let value = 0
    for (let i = 0; i < count; i++) {
      value = (value << 1) | ((this.data[this.bitPosition >> 3] >> (7 - (this.bitPosition & 7))) & 1)
      this.bitPosition++
    }
    return value
  }

  skipBits(count: number) {
    if (count < 0 || this.bitPosition + count > this.bitLength) return false
    this.bitPosition += count
    return true
  }

  readUe(): number | null {
    let leadingZeros = 0
    while (true) {
      const bit = this.readBit()
      if (bit === null) return null
      if (bit) break
      leadingZeros++
      if (leadingZeros > 31) return null
    }
    if (leadingZeros === 0) return 0
    const remainder = this.readBits(leadingZeros)
    if (remainder === null) return null
    return 2 ** leadingZeros - 1 + remainder
  }

  readSe(): number | null {
    const code = this.readUe()
    if (code === null) return null
    return (code & 1) !== 0 ? (code + 1) / 2 : -(code / 2)
  }
}

function removeEmulationPrevention(source: Uint8Array): Uint8Array {
  const output = new Uint8Array(source.length)
  let length = 0
  let zeroRun = 0
  for (const value of source) {
    if (zeroRun >= 2 && value === 0x03) {
      zeroRun = 0
      continue
    }
    output[length++] = value
    zeroRun = value === 0 ? zeroRun + 1 : 0
  }
  return output.subarray(0, length)
}

function skipScalingMatrices(reader: BitReader, count: number): boolean {
  for (let i = 0; i < count; i++) {
    const present = reader.readBit()
    if (present === null) return false
    if (!present) continue
    const size = i < 6 ? 16 : 64
    let lastScale = 8
    let nextScale = 8
    for (let j = 0; j < size; j++) {
      if (nextScale !== 0) {
        const deltaScale = reader.readSe()
        if (deltaScale === null) return false
        nextScale = (lastScale + deltaScale + 256) % 256
      }
      lastScale = nextScale === 0 ? lastScale : nextScale
    }
  }
  return true
}

export function parseH264Sps(rbsp: Uint8Array): ParsedVideoHeader | null {
  const reader = new BitReader(rbsp)
  const profileIdc = reader.readBits(8)
  if (profileIdc === null || !reader.skipBits(16) || reader.readUe() === null) return null

  let chromaFormatIdc = 1
  let separateColourPlaneFlag = false
  if (profileIdc >= 100 || profileIdc === 44 || profileIdc === 83 || profileIdc === 86) {
    const chroma = reader.readUe()
    if (chroma === null || chroma > 3) return null
    chromaFormatIdc = chroma
    if (chromaFormatIdc === 3) {
      const flag = reader.readBit()
      if (flag === null) return null
      separateColourPlaneFlag = flag
    }
    if (reader.readUe() === null || reader.readUe() === null || reader.readBit() === null) return null
    const scalingMatrixPresent = reader.readBit()
    if (scalingMatrixPresent === null) return null
    if (scalingMatrixPresent && !skipScalingMatrices(reader, chromaFormatIdc !== 3 ? 8 : 12)) return null
  }

  if (reader.readUe() === null) return null
  const picOrderCntType = reader.readUe()
  if (picOrderCntType === null) return null
  if (picOrderCntType === 0) {
    if (reader.readUe() === null) return null
  } else if (picOrderCntType === 1) {
    if (reader.readBit() === null || reader.readSe() === null || reader.readSe() === null) return null
    const cycleLength = reader.readUe()
    if (cycleLength === null || cycleLength > 256) return null
    for (let i = 0; i < cycleLength; i++) {
      if (reader.readSe() === null) return null
    }
  } else if (picOrderCntType !== 2) {
    return null
  }

  if (reader.readUe() === null || reader.readBit() === null) return null
  const widthInMbsMinus1 = reader.readUe()
  const heightInMapUnitsMinus1 = reader.readUe()
  if (widthInMbsMinus1 === null || heightInMapUnitsMinus1 === null ||
      widthInMbsMinus1 > 4096 || heightInMapUnitsMinus1 > 4096) return null
  const frameMbsOnlyFlag = reader.readBit()
  if (frameMbsOnlyFlag === null) return null
  if (!frameMbsOnlyFlag && reader.readBit() === null) return null
  if (reader.readBit() === null) return null
  const croppingFlag = reader.readBit()
  if (croppingFlag === null) return null

  let cropLeft = 0
  let cropRight = 0
  let cropTop = 0
  let cropBottom = 0
  if (croppingFlag) {
    const left = reader.readUe()
    const right = reader.readUe()
    const top = reader.readUe()
    const bottom = reader.readUe()
    if (left === null || right === null || top === null || bottom === null) return null
    cropLeft = left
    cropRight = right
    cropTop = top
    cropBottom = bottom
  }

  const frameHeightFactor = frameMbsOnlyFlag ? 1 : 2
  let width = (widthInMbsMinus1 + 1) * 16
  let height = (heightInMapUnitsMinus1 + 1) * 16 * frameHeightFactor
  if (croppingFlag) {
    let cropUnitX: number
    let cropUnitY: number
    if (chromaFormatIdc === 0 || separateColourPlaneFlag) {
      cropUnitX = 1
      cropUnitY = frameHeightFactor
    } else {
      const subWidthC = chromaFormatIdc === 1 ? 2 : chromaFormatIdc === 2 ? 2 : 1
      const subHeightC = chromaFormatIdc === 1 ? 2 : chromaFormatIdc === 2 ? 1 : 1
      cropUnitX = subWidthC
      cropUnitY = subHeightC * frameHeightFactor
    }
    width -= cropUnitX * (cropLeft + cropRight)
    height -= cropUnitY * (cropTop + cropBottom)
  }
  if (width <= 0 || height <= 0 || width > 32768 || height > 32768) return null
  return { width, height, progressive: frameMbsOnlyFlag }
}

export function parseHevcSps(rbsp: Uint8Array): ParsedVideoHeader | null {
  const reader = new BitReader(rbsp)
  if (!reader.skipBits(4)) return null
  const maxSubLayersMinus1 = reader.readBits(3)
  if (maxSubLayersMinus1 === null || reader.readBit() === null || maxSubLayersMinus1 > 6) return null
  if (!reader.skipBits(40)) return null
  const progressiveSource = reader.readBit()
  const interlacedSource = reader.readBit()
  if (progressiveSource === null || interlacedSource === null || !reader.skipBits(54)) return null
  const progressive = progressiveSource && !interlacedSource
    ? true
    : interlacedSource && !progressiveSource
      ? false
      : null

  let profilePresentMask = 0
  let levelPresentMask = 0
  for (let i = 0; i < maxSubLayersMinus1; i++) {
    const profilePresent = reader.readBit()
    const levelPresent = reader.readBit()
    if (profilePresent === null || levelPresent === null) return null
    if (profilePresent) profilePresentMask |= 1 << i
    if (levelPresent) levelPresentMask |= 1 << i
  }
  if (maxSubLayersMinus1 > 0 && !reader.skipBits((8 - maxSubLayersMinus1) * 2)) return null
  for (let i = 0; i < maxSubLayersMinus1; i++) {
    if ((profilePresentMask & (1 << i)) !== 0 && !reader.skipBits(88)) return null
    if ((levelPresentMask & (1 << i)) !== 0 && !reader.skipBits(8)) return null
  }

  if (reader.readUe() === null) return null
  const chromaFormatIdc = reader.readUe()
  if (chromaFormatIdc === null || chromaFormatIdc > 3) return null
  if (chromaFormatIdc === 3 && reader.readBit() === null) return null
  const widthValue = reader.readUe()
  const heightValue = reader.readUe()
  if (widthValue === null || heightValue === null || widthValue > 32768 || heightValue > 32768) return null
  const conformanceWindowFlag = reader.readBit()
  if (conformanceWindowFlag === null) return null

  let left = 0
  let right = 0
  let top = 0
  let bottom = 0
  if (conformanceWindowFlag) {
    const l = reader.readUe()
    const r = reader.readUe()
    const t = reader.readUe()
    const b = reader.readUe()
    if (l === null || r === null || t === null || b === null) return null
    left = l
    right = r
    top = t
    bottom = b
  }
  const subWidthC = chromaFormatIdc === 1 ? 2 : chromaFormatIdc === 2 ? 2 : 1
  const subHeightC = chromaFormatIdc === 1 ? 2 : chromaFormatIdc === 2 ? 1 : 1
  const width = widthValue - subWidthC * (left + right)
  const height = heightValue - subHeightC * (top + bottom)
  if (width <= 0 || height <= 0 || width > 32768 || height > 32768) return null
  return { width, height, progressive }
}

type ScannerPhase = 'search' | 'header' | 'capture' | 'avs' | 'mpeg2-base' | 'mpeg2-ext'

export class VideoStreamScanner {
  private readonly videoPid: number
  private readonly codec: ScannerCodec | null
  private buffer = new Uint8Array(0)
  private synced = false
  private pesActive = false
  private readonly pesHeader = new Uint8Array(9)
  private pesHeaderLength = 0
  private pesSkipRemaining = 0
  private phase: ScannerPhase = 'search'
  private zeroRun = 0
  private captureZeroRun = 0
  private readonly capture = new Uint8Array(MAX_CAPTURE_BYTES)
  private captureLength = 0
  private hevcHeaderFirstByte = -1
  private mpeg2Base = false
  private mpeg2Width = 0
  private mpeg2Height = 0
  private scanResult: ParsedVideoHeader | null = null

  constructor(videoPid: number, videoCodec?: string | null) {
    this.videoPid = videoPid
    this.codec = normalizeVideoCodec(videoCodec)
  }

  get result() {
    return this.scanResult
  }

  push(chunk: Uint8Array): ParsedVideoHeader | null {
    if (this.scanResult !== null) return this.scanResult
    if (!this.codec || !chunk.byteLength) return null
    const merged = new Uint8Array(this.buffer.length + chunk.length)
    merged.set(this.buffer)
    merged.set(chunk, this.buffer.length)
    this.buffer = merged

    if (!this.synced) {
      let syncOffset = -1
      for (let i = 0; i < this.buffer.length; i++) {
        if (this.buffer[i] === 0x47) {
          syncOffset = i
          break
        }
      }
      if (syncOffset < 0) {
        this.buffer = new Uint8Array(0)
        return null
      }
      this.buffer = this.buffer.subarray(syncOffset)
      this.synced = true
    }

    let offset = 0
    while (offset + TS_PACKET_SIZE <= this.buffer.length) {
      this.processPacket(this.buffer.subarray(offset, offset + TS_PACKET_SIZE))
      offset += TS_PACKET_SIZE
      if (this.scanResult !== null) break
    }
    this.buffer = this.buffer.subarray(offset)
    return this.scanResult
  }

  private processPacket(packet: Uint8Array) {
    if (packet[0] !== 0x47) {
      this.synced = false
      return
    }
    const pid = ((packet[1] & 0x1f) << 8) | packet[2]
    if (pid !== this.videoPid) return
    const payloadUnitStart = (packet[1] & 0x40) !== 0
    const adaptationControl = (packet[3] >> 4) & 0x03
    if ((adaptationControl & 0x01) === 0) return
    let offset = 4
    if ((adaptationControl & 0x02) !== 0) {
      if (offset >= TS_PACKET_SIZE) return
      offset += 1 + packet[offset]
    }
    if (offset >= TS_PACKET_SIZE) return
    this.feedPesPayload(packet.subarray(offset), payloadUnitStart)
  }

  private feedPesPayload(payload: Uint8Array, payloadUnitStart: boolean) {
    if (payloadUnitStart) {
      this.pesActive = true
      this.pesHeaderLength = 0
      this.pesSkipRemaining = 0
    } else if (!this.pesActive) {
      return
    }
    if (!payload.length) return
    if (this.pesHeaderLength < 9) {
      const take = Math.min(9 - this.pesHeaderLength, payload.length)
      this.pesHeader.set(payload.subarray(0, take), this.pesHeaderLength)
      this.pesHeaderLength += take
      payload = payload.subarray(take)
      if (this.pesHeaderLength < 9) return
      if (this.pesHeader[0] !== 0 || this.pesHeader[1] !== 0 || this.pesHeader[2] !== 1) {
        this.pesActive = false
        return
      }
      this.pesSkipRemaining = this.pesHeader[8]
    }
    if (this.pesSkipRemaining > 0) {
      const take = Math.min(this.pesSkipRemaining, payload.length)
      this.pesSkipRemaining -= take
      payload = payload.subarray(take)
      if (this.pesSkipRemaining > 0) return
    }
    if (payload.length) this.feedElementary(payload)
  }

  private feedElementary(data: Uint8Array) {
    for (let i = 0; i < data.length && this.scanResult === null; i++) {
      const value = data[i]
      if (this.phase === 'search') {
        if (this.zeroRun >= 2 && value === 1) {
          this.zeroRun = 0
          this.phase = 'header'
        } else if (value === 0) {
          this.zeroRun = Math.min(2, this.zeroRun + 1)
        } else {
          this.zeroRun = 0
        }
        continue
      }

      if (this.phase === 'header') {
        this.zeroRun = 0
        if (this.codec === 'h264') {
          if ((value & 0x1f) === 7) this.beginCapture('capture')
          else this.phase = 'search'
        } else if (this.codec === 'hevc') {
          if (this.hevcHeaderFirstByte === -1) {
            this.hevcHeaderFirstByte = value
          } else {
            const nalType = (this.hevcHeaderFirstByte >> 1) & 0x3f
            this.hevcHeaderFirstByte = -1
            if (nalType === 33) this.beginCapture('capture')
            else this.phase = 'search'
          }
        } else if (this.codec === 'avs' || this.codec === 'avs2' || this.codec === 'avs3') {
          if (value === 0xb0) this.beginCapture('avs')
          else this.phase = 'search'
        } else {
          if (value === 0xb3) this.beginCapture('mpeg2-base')
          else if (value === 0xb5) this.beginCapture('mpeg2-ext')
          else if (this.codec === 'mpeg2' && this.mpeg2Base && (value === 0x00 || value === 0xb7 || value === 0xb8)) {
            this.resolveMpeg2Progressive()
            this.phase = 'search'
          } else {
            this.phase = 'search'
          }
        }
        continue
      }

      if (this.phase === 'capture') {
        if (this.captureZeroRun >= 2 && value === 1) {
          this.finishCapture()
          if (this.scanResult === null) this.phase = 'header'
          this.zeroRun = 0
          continue
        }
        if (this.captureLength < MAX_CAPTURE_BYTES) this.capture[this.captureLength++] = value
        this.captureZeroRun = value === 0 ? Math.min(2, this.captureZeroRun + 1) : 0
        continue
      }

      if (this.phase === 'avs') {
        if (this.captureLength < 7) this.capture[this.captureLength++] = value
        const required = this.codec === 'avs3' ? 7 : 6
        if (this.captureLength < required) continue
        const parsed = this.parseAvsHeader(required)
        if (parsed) {
          this.scanResult = parsed
        } else {
          this.phase = 'search'
          this.zeroRun = 0
        }
        continue
      }

      if (this.phase === 'mpeg2-base') {
        if (this.captureLength < 3) this.capture[this.captureLength++] = value
        if (this.captureLength < 3) continue
        const width = (this.capture[0] << 4) | (this.capture[1] >> 4)
        const height = ((this.capture[1] & 0x0f) << 8) | this.capture[2]
        this.captureLength = 0
        this.phase = 'search'
        this.zeroRun = 0
        if (width > 0 && height > 0 && width <= 4095 && height <= 4095) {
          this.mpeg2Base = true
          this.mpeg2Width = width
          this.mpeg2Height = height
          if (this.codec === 'mpeg1') {
            this.scanResult = { width, height, progressive: true }
          }
        }
        continue
      }

      if (this.phase === 'mpeg2-ext') {
        if (this.captureLength < 3) this.capture[this.captureLength++] = value
        if (this.captureLength < 3) continue
        const header = this.capture
        this.captureLength = 0
        this.phase = 'search'
        this.zeroRun = 0
        if ((header[0] >> 4) === 1 && this.mpeg2Base) {
          const progressive = (header[1] & 0x08) !== 0
          const horizontalExtension = ((header[1] & 0x01) << 1) | (header[2] >> 7)
          const verticalExtension = (header[2] >> 5) & 0x03
          const width = this.mpeg2Width | (horizontalExtension << 12)
          const height = this.mpeg2Height | (verticalExtension << 12)
          if (width > 0 && height > 0 && width <= 32768 && height <= 32768) {
            this.scanResult = { width, height, progressive }
          }
        }
        continue
      }
    }

    if (this.scanResult === null && this.phase === 'capture' && this.captureLength >= 8) {
      this.finishCapture()
      if (this.scanResult !== null) this.phase = 'search'
    }
  }

  private beginCapture(phase: ScannerPhase) {
    this.phase = phase
    this.captureLength = 0
    this.captureZeroRun = 0
    this.zeroRun = 0
    if (phase === 'capture') this.hevcHeaderFirstByte = -1
  }

  private finishCapture() {
    let length = this.captureLength
    while (length > 0 && this.capture[length - 1] === 0) length--
    if (length <= 0) return
    const rbsp = removeEmulationPrevention(this.capture.subarray(0, length))
    const parsed = this.codec === 'hevc' ? parseHevcSps(rbsp) : parseH264Sps(rbsp)
    if (parsed) this.scanResult = parsed
  }

  private parseAvsHeader(required: number): ParsedVideoHeader | null {
    const reader = new BitReader(this.capture.subarray(0, required))
    if (reader.readBits(8) === null || reader.readBits(8) === null) return null
    const progressive = reader.readBit()
    if (progressive === null) return null
    let width: number | null
    let height: number | null
    if (this.codec === 'avs3') {
      width = reader.skipBits(4) ? reader.readBits(14) : null
      if (width === null || !reader.skipBits(1)) return null
      height = reader.readBits(14)
    } else if (this.codec === 'avs2') {
      if (!reader.skipBits(1)) return null
      width = reader.readBits(14)
      height = reader.readBits(14)
    } else {
      width = reader.readBits(14)
      height = reader.readBits(14)
    }
    if (width === null || height === null || width <= 0 || height <= 0) return null
    return { width, height, progressive }
  }

  private resolveMpeg2Progressive() {
    if (this.mpeg2Width <= 0 || this.mpeg2Height <= 0) return
    this.scanResult = { width: this.mpeg2Width, height: this.mpeg2Height, progressive: true }
  }
}

export type StreamVideoProbeOptions = {
  videoPid: number
  videoCodec?: string | null
  signal?: AbortSignal
  live?: boolean
  maxBytes?: number
  timeoutMs?: number
}

/**
 * 实时读取播放流开头的 TS 数据，解析视频序列头/SPS 判断分辨率与隔行。
 * 探测失败或超时返回 null，调用方可回退到运行时媒体信息。
 */
export async function probeStreamVideoInfo(
  url: string,
  options: StreamVideoProbeOptions,
): Promise<StreamVideoInfo | null> {
  const {
    videoPid,
    videoCodec,
    signal,
    live = false,
    maxBytes = DEFAULT_MAX_BYTES,
    timeoutMs = DEFAULT_TIMEOUT_MS,
  } = options
  if (!normalizeVideoCodec(videoCodec) || !Number.isFinite(videoPid) || maxBytes <= 0) return null
  if (signal?.aborted) throw signal.reason

  const controller = new AbortController()
  const onAbort = () => controller.abort(signal?.reason)
  signal?.addEventListener('abort', onAbort, { once: true })
  let timer = globalThis.setTimeout(() => controller.abort(), timeoutMs)
  const extendTimeout = () => {
    globalThis.clearTimeout(timer)
    timer = globalThis.setTimeout(() => controller.abort(), timeoutMs)
  }
  let reader: ReadableStreamDefaultReader<Uint8Array> | undefined
  try {
    const headers: Record<string, string> = {}
    if (!live) headers.Range = `bytes=0-${maxBytes - 1}`
    const response = await fetch(url, { headers, signal: controller.signal, cache: 'no-store' })
    if (!response.ok || !response.body) return null
    reader = response.body.getReader()
    const scanner = new VideoStreamScanner(videoPid, videoCodec)
    let total = 0
    let parsed = null
    let nextExtension = INITIAL_PROBE_BYTES
    while (total < maxBytes) {
      const { done, value } = await reader.read()
      if (done) break
      if (!value?.byteLength) continue
      const part = value.byteLength > maxBytes - total ? value.subarray(0, maxBytes - total) : value
      total += part.byteLength
      parsed = scanner.push(part)
      if (parsed) break
      // 前 4MB 未找到序列头时，将探测范围扩展至最多 16MB，每跨过 4MB 延长一次超时。
      if (total >= nextExtension && nextExtension < maxBytes) {
        extendTimeout()
        nextExtension += INITIAL_PROBE_BYTES
      }
    }
    parsed ??= scanner.result
    if (!parsed) return null
    return {
      ...parsed,
      scan: parsed.progressive === null ? null : parsed.progressive ? 'p' : 'i',
      interlaced: parsed.progressive === null ? null : !parsed.progressive,
    }
  } catch (error) {
    if (signal?.aborted) throw error
    return null
  } finally {
    globalThis.clearTimeout(timer)
    signal?.removeEventListener('abort', onAbort)
    if (reader) void reader.cancel().catch(() => {})
    controller.abort()
  }
}
