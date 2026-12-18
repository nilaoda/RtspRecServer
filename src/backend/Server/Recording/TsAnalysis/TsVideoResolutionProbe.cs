namespace RtspRecServer.Server.Recording.TsAnalysis;

/// <summary>
/// 频道探测专用：从视频基本流中读取序列头/SPS，解析显示分辨率与扫描方式（p/i）。
/// 只解析 TS 载荷中的头信息，不解码图像；解析成功后不再处理该 PID 的负载。
/// </summary>
internal sealed class TsVideoResolutionProbe
{
    private const int MaxCaptureBytes = 512;

    private readonly byte _streamType;
    private readonly byte[] _pesHeader = new byte[9];
    private readonly byte[] _capture = new byte[MaxCaptureBytes];
    private readonly byte[] _rbsp = new byte[MaxCaptureBytes];
    private readonly byte[] _mpeg2Header = new byte[3];
    private int _pesHeaderLength;
    private int _pesSkipRemaining;
    private bool _pesActive;
    private Phase _phase;
    private int _zeroRun;
    private int _captureLength;
    private int _captureZeroRun;
    private int _headerBytesSeen;
    private byte _headerFirstByte;
    private int _mpeg2HeaderLength;
    private bool _mpeg2HasBase;
    private int _mpeg2Width;
    private int _mpeg2Height;

    public TsVideoResolutionProbe(byte streamType)
    {
        _streamType = streamType;
    }

    public static bool Supports(byte streamType) => streamType is
        TsStreamTypes.H264 or TsStreamTypes.Hevc or TsStreamTypes.Mpeg1Video or TsStreamTypes.Mpeg2Video or
        TsStreamTypes.Cavs or TsStreamTypes.Avs2 or TsStreamTypes.Avs3;

    public byte StreamType => _streamType;

    public string? Resolution { get; private set; }

    public void ResetStream()
    {
        _pesHeaderLength = 0;
        _pesSkipRemaining = 0;
        _pesActive = false;
        _phase = Phase.Search;
        _zeroRun = 0;
        _captureLength = 0;
        _captureZeroRun = 0;
        _headerBytesSeen = 0;
        _headerFirstByte = 0;
        _mpeg2HeaderLength = 0;
        _mpeg2HasBase = false;
        _mpeg2Width = 0;
        _mpeg2Height = 0;
    }

    /// <summary>
    /// 送入一个 TS 包中视频 PID 的负载（含 PES 头）。跨包、跨 PES 保持解析状态。
    /// </summary>
    public string? FeedPacket(ReadOnlySpan<byte> payload, bool payloadStart)
    {
        if (Resolution is not null || payload.IsEmpty)
        {
            return Resolution;
        }

        if (payloadStart)
        {
            // PES 边界不打断基本流扫描，序列头或起始码跨 PES 时仍能连续解析。
            _pesHeaderLength = 0;
            _pesSkipRemaining = 0;
            _pesActive = true;
        }
        else if (!_pesActive)
        {
            return null;
        }

        ConsumePes(payload);
        return Resolution;
    }

    private void ConsumePes(ReadOnlySpan<byte> data)
    {
        var offset = 0;
        while (offset < data.Length && Resolution is null)
        {
            if (_pesHeaderLength < 9)
            {
                var take = Math.Min(9 - _pesHeaderLength, data.Length - offset);
                data.Slice(offset, take).CopyTo(_pesHeader.AsSpan(_pesHeaderLength));
                _pesHeaderLength += take;
                offset += take;
                if (_pesHeaderLength < 9)
                {
                    return;
                }

                if (_pesHeader[0] != 0 || _pesHeader[1] != 0 || _pesHeader[2] != 1)
                {
                    _pesActive = false;
                    return;
                }

                _pesSkipRemaining = _pesHeader[8];
            }

            if (_pesSkipRemaining > 0)
            {
                var take = Math.Min(_pesSkipRemaining, data.Length - offset);
                _pesSkipRemaining -= take;
                offset += take;
                if (_pesSkipRemaining > 0)
                {
                    return;
                }
            }

            if (offset < data.Length)
            {
                FeedElementaryStream(data[offset..]);
            }

            return;
        }
    }

    private void FeedElementaryStream(ReadOnlySpan<byte> data)
    {
        var index = 0;
        while (index < data.Length && Resolution is null)
        {
            switch (_phase)
            {
                case Phase.Search:
                    index = ScanForStartCode(data, index);
                    break;
                case Phase.Header:
                    ReadStartCodeHeader(data[index++]);
                    break;
                case Phase.CaptureNal:
                    ReadCapturedNalByte(data[index++]);
                    break;
                case Phase.CaptureAvsHeader:
                    ReadAvsHeaderByte(data[index++]);
                    break;
                case Phase.Mpeg2Sequence:
                case Phase.Mpeg2Extension:
                    ReadMpeg2HeaderByte(data[index++]);
                    break;
            }
        }

        if (Resolution is null && _phase == Phase.CaptureNal && _captureLength >= 8 && TryResolveNal())
        {
            return;
        }
    }

    private int ScanForStartCode(ReadOnlySpan<byte> data, int index)
    {
        if (_zeroRun >= 2 && data[index] == 1)
        {
            _zeroRun = 0;
            _phase = Phase.Header;
            _headerBytesSeen = 0;
            return index + 1;
        }

        if (data[index] == 0)
        {
            if (_zeroRun < 2)
            {
                _zeroRun++;
            }
            return index + 1;
        }

        _zeroRun = 0;
        var nextZero = data[index..].IndexOf((byte)0);
        return nextZero < 0 ? data.Length : index + nextZero;
    }

    private void ReadStartCodeHeader(byte value)
    {
        switch (_streamType)
        {
            case TsStreamTypes.H264:
                if ((value & 0x1F) == 7)
                {
                    BeginCapture(Phase.CaptureNal);
                }
                else
                {
                    EnterSearchAfter(value);
                }
                break;
            case TsStreamTypes.Hevc:
                if (_headerBytesSeen == 0)
                {
                    _headerFirstByte = value;
                    _headerBytesSeen = 1;
                }
                else if (((_headerFirstByte >> 1) & 0x3F) == 33)
                {
                    BeginCapture(Phase.CaptureNal);
                }
                else
                {
                    EnterSearchAfter(value);
                }
                break;
            case TsStreamTypes.Cavs:
            case TsStreamTypes.Avs2:
            case TsStreamTypes.Avs3:
                if (value == 0xB0)
                {
                    BeginCapture(Phase.CaptureAvsHeader);
                }
                else
                {
                    EnterSearchAfter(value);
                }
                break;
            case TsStreamTypes.Mpeg1Video:
            case TsStreamTypes.Mpeg2Video:
                if (value == 0xB3)
                {
                    _phase = Phase.Mpeg2Sequence;
                    _mpeg2HeaderLength = 0;
                }
                else if (value == 0xB5)
                {
                    _phase = Phase.Mpeg2Extension;
                    _mpeg2HeaderLength = 0;
                }
                else if (_streamType == TsStreamTypes.Mpeg2Video && _mpeg2HasBase &&
                         value is 0x00 or 0xB7 or 0xB8)
                {
                    // 仅有序列头、没有序列扩展（MPEG-1 风格）时按逐行处理。
                    ResolveMpeg2Progressive();
                }
                else
                {
                    EnterSearchAfter(value);
                }
                break;
            default:
                EnterSearchAfter(value);
                break;
        }
    }

    private void ReadAvsHeaderByte(byte value)
    {
        if (!AppendCapture(value))
        {
            EnterSearchAfter(value);
            return;
        }

        if (_captureLength < RequiredAvsHeaderBytes())
        {
            return;
        }

        if (TryResolveAvsHeader())
        {
            return;
        }

        EnterSearchAfter(value);
    }

    private void ReadMpeg2HeaderByte(byte value)
    {
        _mpeg2Header[_mpeg2HeaderLength++] = value;
        if (_mpeg2HeaderLength < 3)
        {
            return;
        }

        var wasSequence = _phase == Phase.Mpeg2Sequence;
        _phase = Phase.Search;
        _mpeg2HeaderLength = 0;
        if (wasSequence)
        {
            var width = (_mpeg2Header[0] << 4) | (_mpeg2Header[1] >> 4);
            var height = ((_mpeg2Header[1] & 0x0F) << 8) | _mpeg2Header[2];
            if (width > 0 && height > 0 && width <= 4095 && height <= 4095)
            {
                _mpeg2Width = width;
                _mpeg2Height = height;
                _mpeg2HasBase = true;
                if (_streamType == TsStreamTypes.Mpeg1Video)
                {
                    Resolution = FormatResolution(width, height, progressive: true);
                    return;
                }
            }
            EnterSearchWithTrailingZeros(CountTrailingZeros(_mpeg2Header));
            return;
        }

        if ((_mpeg2Header[0] >> 4) == 1 && _mpeg2HasBase)
        {
            var progressive = (_mpeg2Header[1] & 0x08) != 0;
            var horizontalExtension = ((_mpeg2Header[1] & 0x01) << 1) | (_mpeg2Header[2] >> 7);
            var verticalExtension = (_mpeg2Header[2] >> 5) & 0x03;
            var width = _mpeg2Width | (horizontalExtension << 12);
            var height = _mpeg2Height | (verticalExtension << 12);
            if (TryFormatResolution(width, height, progressive, out var resolution))
            {
                Resolution = resolution;
                return;
            }
        }

        EnterSearchWithTrailingZeros(CountTrailingZeros(_mpeg2Header));
    }

    private void ResolveMpeg2Progressive()
    {
        if (_mpeg2Width <= 0 || _mpeg2Height <= 0)
        {
            return;
        }

        Resolution = FormatResolution(_mpeg2Width, _mpeg2Height, progressive: true);
    }

    private void ReadCapturedNalByte(byte value)
    {
        if (value == 0)
        {
            _captureZeroRun++;
            if (!AppendCapture(value))
            {
                if (!TryResolveNal())
                {
                    EnterSearchWithTrailingZeros(1);
                }
                _captureLength = 0;
                _captureZeroRun = 0;
            }
            return;
        }

        if (value == 1 && _captureZeroRun >= 2)
        {
            if (!TryResolveNal())
            {
                _phase = Phase.Header;
            }
            _captureLength = 0;
            _captureZeroRun = 0;
            _headerBytesSeen = 0;
            return;
        }

        _captureZeroRun = 0;
        if (!AppendCapture(value))
        {
            if (!TryResolveNal())
            {
                EnterSearchAfter(value);
            }
            _captureLength = 0;
            _captureZeroRun = 0;
        }
    }

    private bool AppendCapture(byte value)
    {
        if (_captureLength >= MaxCaptureBytes)
        {
            return false;
        }

        _capture[_captureLength++] = value;
        return true;
    }

    private void BeginCapture(Phase phase)
    {
        _phase = phase;
        _captureLength = 0;
        _captureZeroRun = 0;
        _zeroRun = 0;
    }

    private void EnterSearchAfter(byte value) => EnterSearchWithTrailingZeros(value == 0 ? 1 : 0);

    private void EnterSearchWithTrailingZeros(int zeroCount)
    {
        _phase = Phase.Search;
        _zeroRun = Math.Min(2, zeroCount);
        _captureLength = 0;
        _captureZeroRun = 0;
    }

    private static int CountTrailingZeros(byte[] bytes)
    {
        var count = 0;
        for (var index = bytes.Length - 1; index >= 0 && bytes[index] == 0; index--)
        {
            count++;
        }
        return count;
    }

    private int RequiredAvsHeaderBytes() => _streamType == TsStreamTypes.Avs3 ? 7 : 6;

    private bool TryResolveAvsHeader()
    {
        var reader = new BitReader(_capture.AsSpan(0, RequiredAvsHeaderBytes()));
        if (!reader.TryReadBits(8, out _) ||
            !reader.TryReadBits(8, out _) ||
            !reader.TryReadBit(out var progressive))
        {
            return false;
        }

        uint widthBits;
        uint heightBits;
        if (_streamType == TsStreamTypes.Avs3)
        {
            // field_coded_sequence(1) + library_id(2) + reserved(1)
            if (!reader.TrySkipBits(4) ||
                !reader.TryReadBits(14, out widthBits) ||
                !reader.TrySkipBits(1) ||
                !reader.TryReadBits(14, out heightBits))
            {
                return false;
            }
        }
        else if (_streamType == TsStreamTypes.Avs2)
        {
            // field_coded_sequence(1)
            if (!reader.TrySkipBits(1) ||
                !reader.TryReadBits(14, out widthBits) ||
                !reader.TryReadBits(14, out heightBits))
            {
                return false;
            }
        }
        else if (!reader.TryReadBits(14, out widthBits) ||
                 !reader.TryReadBits(14, out heightBits))
        {
            return false;
        }

        if (!TryFormatResolution((int)widthBits, (int)heightBits, progressive, out var resolution))
        {
            return false;
        }

        Resolution = resolution;
        return true;
    }

    private bool TryResolveNal()
    {
        if (_captureLength == 0)
        {
            return false;
        }

        var length = RemoveEmulationPrevention(_capture.AsSpan(0, _captureLength), _rbsp);
        var resolution = _streamType switch
        {
            TsStreamTypes.H264 => ParseH264Sps(_rbsp.AsSpan(0, length)),
            TsStreamTypes.Hevc => ParseHevcSps(_rbsp.AsSpan(0, length)),
            _ => null
        };
        if (resolution is null)
        {
            return false;
        }

        Resolution = resolution;
        return true;
    }

    private static int RemoveEmulationPrevention(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        var length = 0;
        var zeroRun = 0;
        foreach (var value in source)
        {
            if (zeroRun >= 2 && value == 0x03)
            {
                zeroRun = 0;
                continue;
            }

            destination[length++] = value;
            zeroRun = value == 0 ? zeroRun + 1 : 0;
        }
        return length;
    }

    private static string? ParseH264Sps(ReadOnlySpan<byte> rbsp)
    {
        var reader = new BitReader(rbsp);
        if (!reader.TryReadBits(8, out var profileIdc) ||
            !reader.TrySkipBits(16) ||
            !reader.TryReadUe(out _))
        {
            return null;
        }

        var chromaFormatIdc = 1;
        var separateColourPlaneFlag = false;
        if (profileIdc >= 100 || profileIdc is 44 or 83 or 86)
        {
            if (!reader.TryReadUe(out var chromaFormat) || chromaFormat > 3)
            {
                return null;
            }

            chromaFormatIdc = (int)chromaFormat;
            if (chromaFormatIdc == 3)
            {
                if (!reader.TryReadBit(out separateColourPlaneFlag))
                {
                    return null;
                }
            }

            // bit_depth_luma_minus8, bit_depth_chroma_minus8, qpprime_y_zero_transform_bypass_flag
            if (!reader.TryReadUe(out _) || !reader.TryReadUe(out _) || !reader.TryReadBit(out _) ||
                !reader.TryReadBit(out var scalingMatrixPresent))
            {
                return null;
            }

            if (scalingMatrixPresent &&
                !SkipScalingMatrices(ref reader, chromaFormatIdc != 3 ? 8 : 12))
            {
                return null;
            }
        }

        // log2_max_frame_num_minus4
        if (!reader.TryReadUe(out _) || !reader.TryReadUe(out var picOrderCntType))
        {
            return null;
        }

        if (picOrderCntType == 0)
        {
            if (!reader.TryReadUe(out _))
            {
                return null;
            }
        }
        else if (picOrderCntType == 1)
        {
            if (!reader.TryReadBit(out _) || !reader.TryReadSe(out _) || !reader.TryReadSe(out _) ||
                !reader.TryReadUe(out var cycleLength) || cycleLength > 256)
            {
                return null;
            }

            for (var i = 0; i < cycleLength; i++)
            {
                if (!reader.TryReadSe(out _))
                {
                    return null;
                }
            }
        }
        else if (picOrderCntType != 2)
        {
            return null;
        }

        // max_num_ref_frames, gaps_in_frame_num_value_allowed_flag
        if (!reader.TryReadUe(out _) || !reader.TryReadBit(out _) ||
            !reader.TryReadUe(out var widthInMbsMinus1) || !reader.TryReadUe(out var heightInMapUnitsMinus1) ||
            widthInMbsMinus1 > 4096 || heightInMapUnitsMinus1 > 4096 ||
            !reader.TryReadBit(out var frameMbsOnlyFlag))
        {
            return null;
        }

        if (!frameMbsOnlyFlag && !reader.TryReadBit(out _))
        {
            return null;
        }

        // direct_8x8_inference_flag, frame_cropping_flag
        if (!reader.TryReadBit(out _) || !reader.TryReadBit(out var croppingFlag))
        {
            return null;
        }

        long cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
        if (croppingFlag)
        {
            if (!reader.TryReadUe(out var left) || !reader.TryReadUe(out var right) ||
                !reader.TryReadUe(out var top) || !reader.TryReadUe(out var bottom))
            {
                return null;
            }

            cropLeft = left;
            cropRight = right;
            cropTop = top;
            cropBottom = bottom;
        }

        var frameHeightFactor = frameMbsOnlyFlag ? 1 : 2;
        var width = ((long)widthInMbsMinus1 + 1) * 16;
        var height = ((long)heightInMapUnitsMinus1 + 1) * 16 * frameHeightFactor;

        if (croppingFlag)
        {
            int cropUnitX;
            int cropUnitY;
            if (chromaFormatIdc == 0 || separateColourPlaneFlag)
            {
                cropUnitX = 1;
                cropUnitY = frameHeightFactor;
            }
            else
            {
                var (subWidthC, subHeightC) = chromaFormatIdc switch
                {
                    1 => (2, 2),
                    2 => (2, 1),
                    _ => (1, 1)
                };
                cropUnitX = subWidthC;
                cropUnitY = subHeightC * frameHeightFactor;
            }

            width -= cropUnitX * (cropLeft + cropRight);
            height -= cropUnitY * (cropTop + cropBottom);
        }

        if (width is <= 0 or > 32768 || height is <= 0 or > 32768)
        {
            return null;
        }

        return FormatResolution((int)width, (int)height, frameMbsOnlyFlag);
    }

    private static bool SkipScalingMatrices(ref BitReader reader, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (!reader.TryReadBit(out var present))
            {
                return false;
            }

            if (!present)
            {
                continue;
            }

            var size = i < 6 ? 16 : 64;
            var lastScale = 8;
            var nextScale = 8;
            for (var j = 0; j < size; j++)
            {
                if (nextScale != 0)
                {
                    if (!reader.TryReadSe(out var deltaScale))
                    {
                        return false;
                    }
                    nextScale = (lastScale + deltaScale + 256) % 256;
                }
                lastScale = nextScale == 0 ? lastScale : nextScale;
            }
        }
        return true;
    }

    private static string? ParseHevcSps(ReadOnlySpan<byte> rbsp)
    {
        var reader = new BitReader(rbsp);
        if (!reader.TryReadBits(4, out _) ||
            !reader.TryReadBits(3, out var maxSubLayersMinus1) ||
            !reader.TryReadBit(out _) ||
            maxSubLayersMinus1 > 6)
        {
            return null;
        }

        // general profile_tier_level：跳过 profile_space/tier/profile_idc/compatibility 共 40 位，
        // 读取 progressive_source_flag 与 interlaced_source_flag，再跳过剩余 54 位（含 level_idc）。
        if (!reader.TrySkipBits(40) ||
            !reader.TryReadBit(out var progressiveSource) ||
            !reader.TryReadBit(out var interlacedSource) ||
            !reader.TrySkipBits(54))
        {
            return null;
        }

        bool? progressive = progressiveSource && !interlacedSource
            ? true
            : interlacedSource && !progressiveSource
                ? false
                : null;

        uint profilePresentMask = 0;
        uint levelPresentMask = 0;
        for (var i = 0; i < maxSubLayersMinus1; i++)
        {
            if (!reader.TryReadBit(out var profilePresent) || !reader.TryReadBit(out var levelPresent))
            {
                return null;
            }
            if (profilePresent)
            {
                profilePresentMask |= 1u << i;
            }
            if (levelPresent)
            {
                levelPresentMask |= 1u << i;
            }
        }

        if (maxSubLayersMinus1 > 0 && !reader.TrySkipBits((int)(8 - maxSubLayersMinus1) * 2))
        {
            return null;
        }

        for (var i = 0; i < maxSubLayersMinus1; i++)
        {
            if ((profilePresentMask & (1u << i)) != 0 && !reader.TrySkipBits(88))
            {
                return null;
            }
            if ((levelPresentMask & (1u << i)) != 0 && !reader.TrySkipBits(8))
            {
                return null;
            }
        }

        if (!reader.TryReadUe(out _) ||
            !reader.TryReadUe(out var chromaFormatIdc) || chromaFormatIdc > 3)
        {
            return null;
        }

        if (chromaFormatIdc == 3 && !reader.TryReadBit(out _))
        {
            return null;
        }

        if (!reader.TryReadUe(out var width) || !reader.TryReadUe(out var height) ||
            width > 32768 || height > 32768 || !reader.TryReadBit(out var conformanceWindowFlag))
        {
            return null;
        }

        long left = 0, right = 0, top = 0, bottom = 0;
        if (conformanceWindowFlag)
        {
            if (!reader.TryReadUe(out var leftOffset) || !reader.TryReadUe(out var rightOffset) ||
                !reader.TryReadUe(out var topOffset) || !reader.TryReadUe(out var bottomOffset))
            {
                return null;
            }
            left = leftOffset;
            right = rightOffset;
            top = topOffset;
            bottom = bottomOffset;
        }

        var (subWidthC, subHeightC) = chromaFormatIdc switch
        {
            1 => (2, 2),
            2 => (2, 1),
            _ => (1, 1)
        };
        var finalWidth = (long)width - subWidthC * (left + right);
        var finalHeight = (long)height - subHeightC * (top + bottom);
        if (finalWidth is <= 0 or > 32768 || finalHeight is <= 0 or > 32768)
        {
            return null;
        }

        return FormatResolution((int)finalWidth, (int)finalHeight, progressive);
    }

    private static string FormatResolution(int width, int height, bool? progressive) =>
        progressive switch
        {
            true => $"{width}×{height}p",
            false => $"{width}×{height}i",
            null => $"{width}×{height}"
        };

    private static bool TryFormatResolution(int width, int height, bool? progressive, out string resolution)
    {
        if (width is <= 0 or > 32768 || height is <= 0 or > 32768)
        {
            resolution = string.Empty;
            return false;
        }

        resolution = FormatResolution(width, height, progressive);
        return true;
    }

    private enum Phase
    {
        Search,
        Header,
        CaptureNal,
        CaptureAvsHeader,
        Mpeg2Sequence,
        Mpeg2Extension
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _bitLength;
        private int _bitPosition;

        public BitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _bitLength = data.Length * 8;
            _bitPosition = 0;
        }

        public bool TryReadBit(out bool value)
        {
            if (_bitPosition >= _bitLength)
            {
                value = false;
                return false;
            }

            value = ((_data[_bitPosition >> 3] >> (7 - (_bitPosition & 7))) & 1) != 0;
            _bitPosition++;
            return true;
        }

        public bool TryReadBits(int count, out uint value)
        {
            value = 0;
            if (count < 0 || count > 32 || _bitPosition + count > _bitLength)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                value = (value << 1) | (uint)((_data[_bitPosition >> 3] >> (7 - (_bitPosition & 7))) & 1);
                _bitPosition++;
            }
            return true;
        }

        public bool TrySkipBits(int count)
        {
            if (count < 0 || _bitPosition + count > _bitLength)
            {
                return false;
            }
            _bitPosition += count;
            return true;
        }

        public bool TryReadUe(out uint value)
        {
            value = 0;
            var leadingZeros = 0;
            while (true)
            {
                if (!TryReadBit(out var bit))
                {
                    return false;
                }
                if (bit)
                {
                    break;
                }
                leadingZeros++;
                if (leadingZeros > 31)
                {
                    return false;
                }
            }

            if (leadingZeros == 0)
            {
                return true;
            }

            if (!TryReadBits(leadingZeros, out var remainder))
            {
                return false;
            }
            value = ((1u << leadingZeros) - 1) + remainder;
            return true;
        }

        public bool TryReadSe(out int value)
        {
            value = 0;
            if (!TryReadUe(out var code))
            {
                return false;
            }

            var signed = (code & 1) != 0 ? (long)(code + 1) / 2 : -(long)code / 2;
            if (signed is < int.MinValue or > int.MaxValue)
            {
                return false;
            }
            value = (int)signed;
            return true;
        }
    }
}
