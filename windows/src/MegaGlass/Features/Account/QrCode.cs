// SPDX-License-Identifier: GPL-3.0-only
using System.Text;

namespace MegaGlass.Features.Account;

/// A QR code (ISO/IEC 18004) for a short text: byte mode, error correction level M, versions 1
/// to 10 (up to 213 bytes). Enough for the otpauth address of two-factor authentication.
public sealed class QrCode
{
    public const int MinVersion = 1, MaxVersion = 10;

    /// Error correction level M: the EC codewords of each block, and the blocks of the two
    /// groups (count, data codewords of each block). Index: the version.
    private static readonly (int Ec, int Blocks1, int Data1, int Blocks2, int Data2)[] levelM =
    [
        default,
        (10, 1, 16, 0, 0),
        (16, 1, 28, 0, 0),
        (26, 1, 44, 0, 0),
        (18, 2, 32, 0, 0),
        (24, 2, 43, 0, 0),
        (16, 4, 27, 0, 0),
        (18, 4, 31, 0, 0),
        (22, 2, 38, 2, 39),
        (22, 3, 36, 2, 37),
        (26, 4, 43, 1, 44),
    ];

    /// The centre rows and columns of the alignment patterns. Index: the version.
    private static readonly int[][] alignment =
    [
        [], [], [6, 18], [6, 22], [6, 26], [6, 30], [6, 34], [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50],
    ];

    public int Version { get; }
    /// Modules on each side, without the quiet zone.
    public int Size { get; }
    /// The data mask (0 to 7).
    public int Mask { get; }

    private readonly bool[] modules;
    private readonly bool[] function;

    /// The module in column `x` and row `y` is dark.
    public bool IsDark(int x, int y) => modules[y * Size + x];

    /// The bytes that fit in `version` at level M.
    public static int Capacity(int version) => (DataCodewords(version) * 8 - 4 - CountBits(version)) / 8;

    /// The code for the UTF-8 bytes of `text`; null when it is longer than 213 bytes.
    public static QrCode? Encode(string text, int mask = -1) => Encode(Encoding.UTF8.GetBytes(text), mask);

    /// `mask`: 0 to 7, or -1 for the mask with the lowest penalty.
    public static QrCode? Encode(ReadOnlySpan<byte> data, int mask = -1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mask, -1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mask, 7);
        for (int version = MinVersion; version <= MaxVersion; version++)
        {
            if (data.Length <= Capacity(version)) return new QrCode(version, Codewords(data, version), mask);
        }
        return null;
    }

    private QrCode(int version, byte[] codewords, int mask)
    {
        Version = version;
        Size = version * 4 + 17;
        modules = new bool[Size * Size];
        function = new bool[Size * Size];
        DrawFunctionPatterns();
        DrawCodewords(codewords);
        if (mask < 0)
        {
            int lowest = int.MaxValue;
            for (int candidate = 0; candidate < 8; candidate++)
            {
                ApplyMask(candidate);
                DrawFormatBits(candidate);
                int penalty = Penalty();
                if (penalty < lowest)
                {
                    lowest = penalty;
                    mask = candidate;
                }
                ApplyMask(candidate); // XOR again: back to the unmasked data.
            }
        }
        Mask = mask;
        ApplyMask(mask);
        DrawFormatBits(mask);
    }

    /// The image of the code: 4 bytes (BGRA) for each pixel, dark modules black on white,
    /// `moduleSize` pixels for each module and a quiet zone of `quietZone` modules on each side.
    public byte[] ToBgra(int moduleSize, int quietZone, out int pixels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(moduleSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(quietZone);
        pixels = (Size + quietZone * 2) * moduleSize;
        var image = new byte[pixels * pixels * 4];
        image.AsSpan().Fill(0xFF);
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                if (!IsDark(x, y)) continue;
                for (int dy = 0; dy < moduleSize; dy++)
                {
                    int row = (y + quietZone) * moduleSize + dy;
                    int start = (row * pixels + (x + quietZone) * moduleSize) * 4;
                    for (int dx = 0; dx < moduleSize; dx++)
                    {
                        int pixel = start + dx * 4;
                        image[pixel] = 0;
                        image[pixel + 1] = 0;
                        image[pixel + 2] = 0;
                    }
                }
            }
        }
        return image;
    }

    /// The rows of the code, "1" for a dark module (tests and diagnostics).
    public override string ToString()
    {
        var text = new StringBuilder(Size * (Size + 1));
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++) text.Append(IsDark(x, y) ? '1' : '0');
            text.Append('\n');
        }
        return text.ToString();
    }

    // MARK: Data

    private static int DataCodewords(int version)
    {
        var level = levelM[version];
        return level.Blocks1 * level.Data1 + level.Blocks2 * level.Data2;
    }

    /// The bits of the character count: 8 up to version 9, 16 from version 10.
    private static int CountBits(int version) => version <= 9 ? 8 : 16;

    /// The data and error correction codewords, interleaved in the order of the symbol.
    private static byte[] Codewords(ReadOnlySpan<byte> data, int version)
    {
        int capacity = DataCodewords(version) * 8;
        var bits = new BitBuffer(capacity);
        bits.Append(0b0100, 4); // Byte mode.
        bits.Append(data.Length, CountBits(version));
        foreach (byte value in data) bits.Append(value, 8);
        bits.Append(0, Math.Min(4, capacity - bits.Length)); // Terminator.
        bits.Append(0, (8 - bits.Length % 8) % 8);
        for (int pad = 0xEC; bits.Length < capacity; pad ^= 0xEC ^ 0x11) bits.Append(pad, 8);
        byte[] stream = bits.ToBytes();

        var level = levelM[version];
        int blockCount = level.Blocks1 + level.Blocks2;
        var blocks = new byte[blockCount][];
        var corrections = new byte[blockCount][];
        byte[] divisor = ReedSolomonDivisor(level.Ec);
        for (int index = 0, offset = 0; index < blockCount; index++)
        {
            int length = index < level.Blocks1 ? level.Data1 : level.Data2;
            blocks[index] = stream.AsSpan(offset, length).ToArray();
            corrections[index] = ReedSolomonRemainder(blocks[index], divisor);
            offset += length;
        }

        var result = new List<byte>(stream.Length + blockCount * level.Ec);
        int longest = Math.Max(level.Data1, level.Data2);
        for (int i = 0; i < longest; i++)
        {
            foreach (var block in blocks)
            {
                if (i < block.Length) result.Add(block[i]);
            }
        }
        for (int i = 0; i < level.Ec; i++)
        {
            foreach (var correction in corrections) result.Add(correction[i]);
        }
        return [.. result];
    }

    /// The generator polynomial of degree `degree`, without its leading 1, highest power first.
    internal static byte[] ReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            // Multiply by (x - root): the coefficients shift by one and add root times themselves.
            for (int j = 0; j < degree; j++)
            {
                result[j] = Multiply(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = Multiply(root, 0x02);
        }
        return result;
    }

    /// The error correction codewords of `data`.
    internal static byte[] ReedSolomonRemainder(ReadOnlySpan<byte> data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (byte value in data)
        {
            byte factor = (byte)(value ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++) result[i] ^= Multiply(divisor[i], factor);
        }
        return result;
    }

    /// Multiplication in GF(2^8) with the QR polynomial x^8 + x^4 + x^3 + x^2 + 1.
    private static byte Multiply(byte x, byte y)
    {
        int product = 0;
        for (int i = 7; i >= 0; i--)
        {
            product = (product << 1) ^ ((product >> 7) * 0x11D);
            product ^= ((y >> i) & 1) * x;
        }
        return (byte)product;
    }

    // MARK: Modules

    private void Set(int x, int y, bool dark) => modules[y * Size + x] = dark;

    private void SetFunction(int x, int y, bool dark)
    {
        modules[y * Size + x] = dark;
        function[y * Size + x] = true;
    }

    private void DrawFunctionPatterns()
    {
        for (int i = 0; i < Size; i++)
        {
            SetFunction(6, i, i % 2 == 0);
            SetFunction(i, 6, i % 2 == 0);
        }
        DrawFinder(3, 3);
        DrawFinder(Size - 4, 3);
        DrawFinder(3, Size - 4);
        int[] centres = alignment[Version];
        for (int i = 0; i < centres.Length; i++)
        {
            for (int j = 0; j < centres.Length; j++)
            {
                // Not over the three finder patterns.
                bool corner = (i == 0 && j == 0) || (i == 0 && j == centres.Length - 1) || (i == centres.Length - 1 && j == 0);
                if (!corner) DrawAlignment(centres[i], centres[j]);
            }
        }
        DrawFormatBits(0); // Reserves the area; the chosen mask draws it again.
        DrawVersion();
    }

    /// A finder pattern with its light separator, around the centre (x, y).
    private void DrawFinder(int x, int y)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
                int column = x + dx, row = y + dy;
                if (column >= 0 && column < Size && row >= 0 && row < Size) SetFunction(column, row, distance != 2 && distance != 4);
            }
        }
    }

    private void DrawAlignment(int x, int y)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++) SetFunction(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
        }
    }

    /// The level (M is 00) and the mask, with their BCH code, twice; and the dark module.
    private void DrawFormatBits(int mask)
    {
        int data = (0b00 << 3) | mask;
        int remainder = data;
        for (int i = 0; i < 10; i++) remainder = (remainder << 1) ^ ((remainder >> 9) * 0x537);
        int bits = ((data << 10) | remainder) ^ 0x5412;

        for (int i = 0; i <= 5; i++) SetFunction(8, i, Bit(bits, i));
        SetFunction(8, 7, Bit(bits, 6));
        SetFunction(8, 8, Bit(bits, 7));
        SetFunction(7, 8, Bit(bits, 8));
        for (int i = 9; i < 15; i++) SetFunction(14 - i, 8, Bit(bits, i));

        for (int i = 0; i < 8; i++) SetFunction(Size - 1 - i, 8, Bit(bits, i));
        for (int i = 8; i < 15; i++) SetFunction(8, Size - 15 + i, Bit(bits, i));
        SetFunction(8, Size - 8, true);
    }

    /// The version with its BCH code, twice (from version 7).
    private void DrawVersion()
    {
        if (Version < 7) return;
        int remainder = Version;
        for (int i = 0; i < 12; i++) remainder = (remainder << 1) ^ ((remainder >> 11) * 0x1F25);
        int bits = (Version << 12) | remainder;
        for (int i = 0; i < 18; i++)
        {
            bool dark = Bit(bits, i);
            int a = Size - 11 + i % 3, b = i / 3;
            SetFunction(a, b, dark);
            SetFunction(b, a, dark);
        }
    }

    /// The codewords in the zigzag of two-module columns, from the bottom right. The remainder
    /// bits stay light.
    private void DrawCodewords(byte[] codewords)
    {
        int index = 0, total = codewords.Length * 8;
        for (int right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5; // Skip the vertical timing pattern.
            bool upward = ((right + 1) & 2) == 0;
            for (int step = 0; step < Size; step++)
            {
                int y = upward ? Size - 1 - step : step;
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    if (function[y * Size + x] || index >= total) continue;
                    Set(x, y, Bit(codewords[index >> 3], 7 - (index & 7)));
                    index++;
                }
            }
        }
    }

    private void ApplyMask(int mask)
    {
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                if (function[y * Size + x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (invert) modules[y * Size + x] ^= true;
            }
        }
    }

    // MARK: Mask penalty (ISO/IEC 18004, 7.8.3)

    private const int PenaltyRun = 3, PenaltyBlock = 3, PenaltyFinder = 40, PenaltyBalance = 10;

    internal int Penalty()
    {
        int result = 0;
        Span<int> history = stackalloc int[7];
        for (int pass = 0; pass < 2; pass++)
        {
            bool rows = pass == 0;
            for (int line = 0; line < Size; line++)
            {
                bool color = false;
                int run = 0;
                history.Clear();
                for (int position = 0; position < Size; position++)
                {
                    bool dark = rows ? IsDark(position, line) : IsDark(line, position);
                    if (dark == color)
                    {
                        run++;
                        if (run == 5) result += PenaltyRun;
                        else if (run > 5) result++;
                    }
                    else
                    {
                        AddHistory(run, history);
                        if (!color) result += CountFinderPatterns(history) * PenaltyFinder;
                        color = dark;
                        run = 1;
                    }
                }
                result += TerminateAndCount(color, run, history) * PenaltyFinder;
            }
        }

        for (int y = 0; y < Size - 1; y++)
        {
            for (int x = 0; x < Size - 1; x++)
            {
                bool dark = IsDark(x, y);
                if (dark == IsDark(x + 1, y) && dark == IsDark(x, y + 1) && dark == IsDark(x + 1, y + 1)) result += PenaltyBlock;
            }
        }

        int darkCount = modules.Count(m => m);
        int total = Size * Size;
        // 10 points for each full 5% step away from half dark.
        int steps = (Math.Abs(darkCount * 20 - total * 10) + total - 1) / total - 1;
        result += steps * PenaltyBalance;
        return result;
    }

    /// The light area around the symbol counts as light modules before the first run and after
    /// the last one.
    private void AddHistory(int run, Span<int> history)
    {
        if (history[0] == 0) run += Size;
        for (int i = history.Length - 1; i > 0; i--) history[i] = history[i - 1];
        history[0] = run;
    }

    /// 1:1:3:1:1 (dark, light, dark, light, dark) with 4 light modules on one side.
    private static int CountFinderPatterns(ReadOnlySpan<int> history)
    {
        int n = history[1];
        bool core = n > 0 && history[2] == n && history[3] == n * 3 && history[4] == n && history[5] == n;
        return (core && history[0] >= n * 4 && history[6] >= n ? 1 : 0)
             + (core && history[6] >= n * 4 && history[0] >= n ? 1 : 0);
    }

    private int TerminateAndCount(bool color, int run, Span<int> history)
    {
        if (color)
        {
            AddHistory(run, history);
            run = 0;
        }
        run += Size;
        AddHistory(run, history);
        return CountFinderPatterns(history);
    }

    private static bool Bit(int value, int index) => ((value >> index) & 1) != 0;

    private sealed class BitBuffer(int capacity)
    {
        private readonly byte[] bytes = new byte[(capacity + 7) / 8];

        public int Length { get; private set; }

        public void Append(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0) bytes[Length >> 3] |= (byte)(0x80 >> (Length & 7));
                Length++;
            }
        }

        public byte[] ToBytes() => bytes;
    }
}
