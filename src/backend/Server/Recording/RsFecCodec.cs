using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;

namespace RtspRecServer.Server.Recording;

// 参考 rtp2httpd/rs_fec.c：GF(256) 多项式为 0x1d；k=100、m=5 使用其逆向得到的固定生成矩阵，
// 其他参数回退到 Vandermonde 生成矩阵。
internal sealed class RsFecGenerator
{
    private const int FieldSize = 255;
    private const int Modulus = 0x1d;
    private static readonly object Sync = new();
    private static readonly Dictionary<(int K, int M), RsFecGenerator?> Cache = new();
    private static readonly byte[] Exp = new byte[FieldSize];
    private static readonly byte[] Log = new byte[256];
    // 预先展开 GF(256) 乘法表，替代逐字节 exp/log 和取模运算。
    private static readonly byte[] MultiplyTable = new byte[256 * 256];
    // 每个系数对应的 16 字节低/高半字节表，供 SSSE3/AVX2 PSHUFB 路径复用。
    private static readonly byte[] NibbleTable = new byte[256 * 32];

    private static readonly byte[] G0K100 =
    [
        0x20, 0x85, 0x89, 0xdf, 0xd0, 0x65, 0xb2, 0xf4, 0x44, 0x56, 0x3f, 0x25, 0x73, 0x51, 0x48, 0x62,
        0x75, 0x74, 0x91, 0x7d, 0xfa, 0xaf, 0x25, 0x9d, 0xdf, 0x9b, 0x94, 0xc7, 0x53, 0x65, 0xa0, 0x81,
        0xde, 0x07, 0xf8, 0x3f, 0x09, 0x94, 0xdf, 0x5c, 0x7d, 0x3e, 0x24, 0xc5, 0xd4, 0x7c, 0xf4, 0xfe,
        0x71, 0x7f, 0x2d, 0x46, 0x43, 0x0e, 0x10, 0x38, 0xe6, 0xeb, 0x45, 0x90, 0x25, 0xc2, 0x08, 0x37,
        0xe0, 0x9e, 0xb7, 0x84, 0x55, 0x98, 0x50, 0xd0, 0xf1, 0x15, 0x30, 0xdf, 0xa2, 0x7c, 0x3b, 0xee,
        0x6b, 0xaa, 0xc8, 0x20, 0xce, 0xf9, 0x38, 0x26, 0xb7, 0x80, 0x76, 0x2f, 0xa5, 0xeb, 0x33, 0x13,
        0x1b, 0x1c, 0x12, 0x14,
    ];

    private static readonly byte[] G4K100 =
    [
        0x3c, 0x66, 0xa8, 0x11, 0xcc, 0xfa, 0x41, 0x6f, 0x0a, 0x26, 0x39, 0xf6, 0xa0, 0xab, 0x97, 0x84,
        0x82, 0x69, 0xd4, 0x43, 0xb9, 0xdc, 0x1d, 0xfe, 0xb0, 0xe2, 0x4e, 0x60, 0x08, 0x83, 0x29, 0x24,
        0xdb, 0xd8, 0xce, 0x12, 0x8d, 0x99, 0x4b, 0x3c, 0x8b, 0x14, 0x0d, 0x4d, 0xa4, 0x60, 0xe0, 0x47,
        0xeb, 0xe8, 0x70, 0x17, 0x20, 0xfd, 0x61, 0x65, 0x45, 0xc2, 0xcc, 0x2f, 0xc7, 0xce, 0xb5, 0x65,
        0x0d, 0x74, 0x26, 0x32, 0x39, 0x76, 0x3a, 0x5e, 0x21, 0x20, 0xb5, 0xd9, 0x75, 0x59, 0xf5, 0xf2,
        0x3d, 0xb4, 0x91, 0x50, 0x23, 0xaa, 0x74, 0xf2, 0xae, 0x94, 0x03, 0x71, 0xcd, 0xf0, 0x97, 0xa5,
        0xf5, 0xe8, 0xc4, 0xd8,
    ];

    static RsFecGenerator()
    {
        byte x = 0x01;
        ushort y = 0x01;
        for (var i = 0; i < FieldSize; i++)
        {
            Exp[i] = x;
            y <<= 1;
            if ((y & 0x100) != 0)
            {
                y ^= Modulus;
            }

            y &= 0xFF;
            x = (byte)y;
        }

        for (var i = 0; i < FieldSize; i++)
        {
            Log[Exp[i]] = (byte)i;
        }

        for (var a = 0; a < 256; a++)
        {
            var multiplyBase = a << 8;
            if (a != 0)
            {
                var logA = Log[a];
                for (var b = 1; b < 256; b++)
                {
                    MultiplyTable[multiplyBase | b] = Exp[(logA + Log[b]) % FieldSize];
                }
            }

            var nibbleBase = a << 5;
            for (var n = 0; n < 16; n++)
            {
                NibbleTable[nibbleBase + n] = MultiplyTable[multiplyBase | n];
                NibbleTable[nibbleBase + 16 + n] = MultiplyTable[multiplyBase | (n << 4)];
            }
        }
    }

    private RsFecGenerator(int k, int m, byte[][] rows)
    {
        K = k;
        M = m;
        Rows = rows;
    }

    public int K { get; }
    public int M { get; }
    public byte[][] Rows { get; }

    public static RsFecGenerator? Get(int k, int m)
    {
        lock (Sync)
        {
            if (Cache.TryGetValue((k, m), out var existing))
            {
                return existing;
            }

            var created = Build(k, m);
            Cache[(k, m)] = created;
            return created;
        }
    }

    internal static byte Multiply(byte a, byte b) => MultiplyTable[(a << 8) | b];

    // GF(256) 乘法按半字节分解为两张 16 字节表：mul(c, x) = low[x & 0xF] ^ high[x >> 4]，
    // x86 使用 SSSE3/AVX2 PSHUFB、ARM64 使用 AdvSimd TBL，其余 CPU 回退到预展开查表。
    internal static void XorMultiply(ReadOnlySpan<byte> source, int coefficient, Span<byte> target)
    {
        if (coefficient == 0 || source.IsEmpty || target.IsEmpty)
        {
            return;
        }

        var length = Math.Min(source.Length, target.Length);
        ref var sourceRef = ref MemoryMarshal.GetReference(source);
        ref var targetRef = ref MemoryMarshal.GetReference(target);
        ref var tableRef = ref MemoryMarshal.GetArrayDataReference(MultiplyTable);
        var tableBase = coefficient << 8;
        var index = 0;

#if NETCOREAPP
        if (Avx2.IsSupported && length >= 32)
        {
            ref var nibbleRef = ref MemoryMarshal.GetArrayDataReference(NibbleTable);
            var nibbleBase = coefficient << 5;
            var lowTable128 = Vector128.LoadUnsafe(ref Unsafe.Add(ref nibbleRef, nibbleBase));
            var highTable128 = Vector128.LoadUnsafe(ref Unsafe.Add(ref nibbleRef, nibbleBase + 16));
            var lowTable = Vector256.Create(lowTable128, lowTable128);
            var highTable = Vector256.Create(highTable128, highTable128);
            var nibbleMask = Vector256.Create(Vector128.Create((byte)0x0F));
            for (; index + 32 <= length; index += 32)
            {
                var input = Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, index));
                var low = input & nibbleMask;
                var high = Avx2.ShiftRightLogical(input.AsUInt16(), 4).AsByte() & nibbleMask;
                var product = Avx2.Shuffle(lowTable, low) ^ Avx2.Shuffle(highTable, high);
                var output = Vector256.LoadUnsafe(ref Unsafe.Add(ref targetRef, index)) ^ product;
                output.StoreUnsafe(ref Unsafe.Add(ref targetRef, index));
            }
        }
        if (Ssse3.IsSupported && index + 16 <= length)
        {
            ref var nibbleRef = ref MemoryMarshal.GetArrayDataReference(NibbleTable);
            var nibbleBase = coefficient << 5;
            var lowTable = Vector128.LoadUnsafe(ref Unsafe.Add(ref nibbleRef, nibbleBase));
            var highTable = Vector128.LoadUnsafe(ref Unsafe.Add(ref nibbleRef, nibbleBase + 16));
            var nibbleMask = Vector128.Create((byte)0x0F);
            for (; index + 16 <= length; index += 16)
            {
                var input = Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, index));
                var low = input & nibbleMask;
                var high = Sse2.ShiftRightLogical(input.AsUInt16(), 4).AsByte() & nibbleMask;
                var product = Ssse3.Shuffle(lowTable, low) ^ Ssse3.Shuffle(highTable, high);
                var output = Vector128.LoadUnsafe(ref Unsafe.Add(ref targetRef, index)) ^ product;
                output.StoreUnsafe(ref Unsafe.Add(ref targetRef, index));
            }
        }
        else if (AdvSimd.Arm64.IsSupported && index + 16 <= length)
        {
            ref var nibbleRef = ref MemoryMarshal.GetArrayDataReference(NibbleTable);
            var nibbleBase = coefficient << 5;
            var lowTable = Vector128.LoadUnsafe(ref Unsafe.Add(ref nibbleRef, nibbleBase));
            var highTable = Vector128.LoadUnsafe(ref Unsafe.Add(ref nibbleRef, nibbleBase + 16));
            var nibbleMask = Vector128.Create((byte)0x0F);
            for (; index + 16 <= length; index += 16)
            {
                var input = Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, index));
                var low = input & nibbleMask;
                var high = AdvSimd.ShiftRightLogical(input, 4) & nibbleMask;
                var product = AdvSimd.Arm64.VectorTableLookup(lowTable, low) ^
                              AdvSimd.Arm64.VectorTableLookup(highTable, high);
                var output = Vector128.LoadUnsafe(ref Unsafe.Add(ref targetRef, index)) ^ product;
                output.StoreUnsafe(ref Unsafe.Add(ref targetRef, index));
            }
        }
#endif
        for (; index < length; index++)
        {
            Unsafe.Add(ref targetRef, index) ^= Unsafe.Add(ref tableRef, tableBase | source[index]);
        }
    }

    private static byte Inverse(byte value)
    {
        if (value == 0)
        {
            throw new InvalidOperationException("GF(256) 中零没有逆元");
        }

        return Exp[(FieldSize - Log[value]) % FieldSize];
    }

    private static RsFecGenerator? Build(int k, int m)
    {
        if (k is <= 0 or > 255 || m is <= 0 or > 32 || k + m > FieldSize)
        {
            return null;
        }

        if (k == 100 && m == 5)
        {
            var rows = new byte[m][];
            for (var i = 0; i < m; i++)
            {
                rows[i] = new byte[k];
                for (var j = 0; j < k; j++)
                {
                    if (i < 4)
                    {
                        var group = j / 4;
                        var position = j % 4;
                        rows[i][j] = G0K100[group * 4 + (position ^ i)];
                    }
                    else if (i == 4)
                    {
                        rows[i][j] = G4K100[j];
                    }
                }
            }

            return new RsFecGenerator(k, m, rows);
        }

        var left = new byte[m][];
        for (var i = 0; i < m; i++)
        {
            left[i] = new byte[k];
            for (var j = 0; j < k; j++)
            {
                left[i][j] = Exp[((k + i) * j) % FieldSize];
            }
        }

        var right = new byte[k][];
        for (var i = 0; i < k; i++)
        {
            right[i] = new byte[k];
            for (var j = 0; j < k; j++)
            {
                right[i][j] = Exp[(i * j) % FieldSize];
            }
        }

        var inverse = Invert(right);
        if (inverse is null)
        {
            return null;
        }

        var generated = new byte[m][];
        for (var row = 0; row < m; row++)
        {
            generated[row] = new byte[k];
            for (var col = 0; col < k; col++)
            {
                var value = (byte)0;
                for (var index = 0; index < k; index++)
                {
                    if (left[row][index] != 0 && inverse[index][col] != 0)
                    {
                        value ^= Multiply(left[row][index], inverse[index][col]);
                    }
                }

                generated[row][col] = value;
            }
        }

        return new RsFecGenerator(k, m, generated);
    }

    internal static byte[][]? Invert(byte[][] input)
    {
        var size = input.Length;
        if (size == 0)
        {
            return null;
        }

        // 生成矩阵行会被缓存复用，求逆在副本上进行，避免修改共享矩阵。
        var matrix = new byte[size][];
        for (var i = 0; i < size; i++)
        {
            matrix[i] = (byte[])input[i].Clone();
        }

        var inverse = new byte[size][];
        for (var i = 0; i < size; i++)
        {
            inverse[i] = new byte[size];
            inverse[i][i] = 1;
        }

        for (var col = 0; col < size; col++)
        {
            var pivot = col;
            while (pivot < size && matrix[pivot][col] == 0)
            {
                pivot++;
            }

            if (pivot == size)
            {
                return null;
            }

            if (pivot != col)
            {
                (matrix[col], matrix[pivot]) = (matrix[pivot], matrix[col]);
                (inverse[col], inverse[pivot]) = (inverse[pivot], inverse[col]);
            }

            var pivotRow = matrix[col];
            var inversePivotRow = inverse[col];
            var pivotValue = pivotRow[col];
            if (pivotValue != 1)
            {
                var factor = Inverse(pivotValue);
                var factorBase = factor << 8;
                for (var j = 0; j < size; j++)
                {
                    pivotRow[j] = MultiplyTable[factorBase | pivotRow[j]];
                    inversePivotRow[j] = MultiplyTable[factorBase | inversePivotRow[j]];
                }
            }

            for (var row = 0; row < size; row++)
            {
                if (row == col)
                {
                    continue;
                }

                var factor = matrix[row][col];
                if (factor == 0)
                {
                    continue;
                }

                var currentRow = matrix[row];
                var inverseRow = inverse[row];
                var factorBase = factor << 8;
                for (var j = 0; j < size; j++)
                {
                    currentRow[j] ^= MultiplyTable[factorBase | pivotRow[j]];
                    inverseRow[j] ^= MultiplyTable[factorBase | inversePivotRow[j]];
                }
            }
        }

        return inverse;
    }
}
