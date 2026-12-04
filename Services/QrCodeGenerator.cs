using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clip2PC.Services;

/// <summary>
/// Dependency-free ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level M, Versions 1-4)
/// producing a crisp WPF BitmapSource for local IP:port pairing.
/// </summary>
public static class QrCodeGenerator
{
    private readonly record struct VersionSpec(
        int Version,
        int Size,
        int DataBytes,
        int EcBytesPerBlock,
        int BlockCount,
        int AlignmentCenter);

    // ECC Level M specifications for Versions 1..4 (supports up to 62 UTF-8 bytes)
    private static readonly VersionSpec[] Specs =
    [
        new(1, 21, 16, 10, 1, -1),
        new(2, 25, 28, 16, 1, 18),
        new(3, 29, 44, 26, 1, 22),
        new(4, 33, 64, 18, 2, 26),
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeGenerator()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
                x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++)
            GfExp[i] = GfExp[i - 255];
    }

    public static BitmapSource GenerateBitmap(string text, int pixelsPerModule = 6, int quietZoneModules = 3)
    {
        bool[,] matrix = EncodeMatrix(text);
        int modules = matrix.GetLength(0);
        int totalModules = modules + quietZoneModules * 2;
        int imgSize = totalModules * pixelsPerModule;

        var wb = new WriteableBitmap(imgSize, imgSize, 96, 96, PixelFormats.Bgra32, null);
        byte[] pixels = new byte[imgSize * imgSize * 4];

        // Fill crisp white background (#FFFFFF)
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;     // B
            pixels[i + 1] = 255; // G
            pixels[i + 2] = 255; // R
            pixels[i + 3] = 255; // A
        }

        // Paint dark modules (#161618 matte black)
        for (int r = 0; r < modules; r++)
        {
            for (int c = 0; c < modules; c++)
            {
                if (!matrix[r, c])
                    continue;

                int startY = (r + quietZoneModules) * pixelsPerModule;
                int startX = (c + quietZoneModules) * pixelsPerModule;

                for (int dy = 0; dy < pixelsPerModule; dy++)
                {
                    int rowOffset = (startY + dy) * imgSize * 4;
                    for (int dx = 0; dx < pixelsPerModule; dx++)
                    {
                        int idx = rowOffset + (startX + dx) * 4;
                        pixels[idx] = 0x18;     // B
                        pixels[idx + 1] = 0x16; // G
                        pixels[idx + 2] = 0x16; // R
                        pixels[idx + 3] = 0xFF; // A
                    }
                }
            }
        }

        wb.WritePixels(new Int32Rect(0, 0, imgSize, imgSize), pixels, imgSize * 4, 0);
        wb.Freeze();
        return wb;
    }

    public static bool[,] EncodeMatrix(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        VersionSpec spec = SelectVersion(utf8.Length);

        byte[] dataCodewords = BuildDataCodewords(utf8, spec.DataBytes);
        byte[] finalStream = BuildInterleavedStream(dataCodewords, spec);

        int size = spec.Size;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, spec);
        PlaceDataBits(modules, isFunction, finalStream);

        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,] bestMatrix = modules;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunction, mask);
            DrawFormatBits(candidate, mask); // ECC Level M = 0b00

            int penalty = ComputePenalty(candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestMatrix = candidate;
            }
        }

        _ = bestMask;
        return bestMatrix;
    }

    private static VersionSpec SelectVersion(int byteLength)
    {
        foreach (VersionSpec spec in Specs)
        {
            // Byte mode overhead: 4 bits mode + 8 bits length = 12 bits -> max payload = DataBytes - 2
            if (byteLength <= spec.DataBytes - 2)
                return spec;
        }
        throw new ArgumentException($"QR text too long ({byteLength} bytes; max 62 bytes).");
    }

    private static byte[] BuildDataCodewords(byte[] payload, int capacityBytes)
    {
        var bits = new List<int>(capacityBytes * 8);

        // Mode indicator: Byte (0100)
        AppendBits(bits, 0b0100, 4);
        // Character count (8 bits for Versions 1..9)
        AppendBits(bits, payload.Length, 8);
        foreach (byte b in payload)
            AppendBits(bits, b, 8);

        // Terminator (up to 4 zero bits)
        int totalBits = capacityBytes * 8;
        int terminator = Math.Min(4, totalBits - bits.Count);
        AppendBits(bits, 0, terminator);

        // Pad to byte boundary
        while (bits.Count % 8 != 0)
            bits.Add(0);

        byte[] codewords = new byte[capacityBytes];
        int cwIdx = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            int val = 0;
            for (int b = 0; b < 8; b++)
                val = (val << 1) | bits[i + b];
            codewords[cwIdx++] = (byte)val;
        }

        // Alternating pad bytes 0xEC, 0x11
        bool toggle = true;
        while (cwIdx < capacityBytes)
        {
            codewords[cwIdx++] = toggle ? (byte)0xEC : (byte)0x11;
            toggle = !toggle;
        }

        return codewords;
    }

    private static byte[] BuildInterleavedStream(byte[] dataCodewords, VersionSpec spec)
    {
        int blocks = spec.BlockCount;
        int blockDataLen = spec.DataBytes / blocks;
        int ecLen = spec.EcBytesPerBlock;

        byte[] rsGen = ComputeRsGenerator(ecLen);
        var dataBlocks = new byte[blocks][];
        var ecBlocks = new byte[blocks][];

        for (int b = 0; b < blocks; b++)
        {
            dataBlocks[b] = new byte[blockDataLen];
            Array.Copy(dataCodewords, b * blockDataLen, dataBlocks[b], 0, blockDataLen);
            ecBlocks[b] = ComputeRsRemainder(dataBlocks[b], rsGen);
        }

        var result = new byte[spec.DataBytes + blocks * ecLen];
        int idx = 0;

        for (int i = 0; i < blockDataLen; i++)
            for (int b = 0; b < blocks; b++)
                result[idx++] = dataBlocks[b][i];

        for (int i = 0; i < ecLen; i++)
            for (int b = 0; b < blocks; b++)
                result[idx++] = ecBlocks[b][i];

        return result;
    }

    private static byte[] ComputeRsGenerator(int degree)
    {
        byte[] gen = [1];
        for (int i = 0; i < degree; i++)
        {
            byte root = GfExp[i];
            byte[] next = new byte[gen.Length + 1];
            for (int j = 0; j < gen.Length; j++)
            {
                next[j] ^= gen[j];
                next[j + 1] ^= GfMul(gen[j], root);
            }
            gen = next;
        }
        return gen;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] gen)
    {
        int ecLen = gen.Length - 1;
        byte[] rem = new byte[ecLen];

        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecLen - 1);
            rem[ecLen - 1] = 0;
            for (int i = 0; i < ecLen; i++)
                rem[i] ^= GfMul(gen[i + 1], factor);
        }

        return rem;
    }

    private static byte GfMul(byte a, byte b)
    {
        if (a == 0 || b == 0)
            return 0;
        return GfExp[GfLog[a] + GfLog[b]];
    }

    private static void DrawFunctionPatterns(bool[,] m, bool[,] f, VersionSpec spec)
    {
        int size = spec.Size;

        // Three 7x7 finder patterns + 1-module white separator
        DrawFinder(m, f, 0, 0);
        DrawFinder(m, f, 0, size - 7);
        DrawFinder(m, f, size - 7, 0);

        // Timing patterns
        for (int i = 8; i < size - 8; i++)
        {
            bool dark = i % 2 == 0;
            SetFunc(m, f, 6, i, dark);
            SetFunc(m, f, i, 6, dark);
        }

        // Alignment pattern (Versions 2..4 have 1 center at (center, center))
        if (spec.AlignmentCenter > 0)
            DrawAlignment(m, f, spec.AlignmentCenter, spec.AlignmentCenter);

        // Dark module
        SetFunc(m, f, 4 * spec.Version + 9, 8, true);

        // Reserve format info areas
        for (int i = 0; i < 9; i++)
        {
            if (i != 6)
            {
                f[8, i] = true;
                f[i, 8] = true;
            }
        }
        for (int i = 0; i < 8; i++)
        {
            f[8, size - 1 - i] = true;
            if (i < 7)
                f[size - 1 - i, 8] = true;
        }
    }

    private static void DrawFinder(bool[,] m, bool[,] f, int row, int col)
    {
        int size = m.GetLength(0);
        for (int dr = -1; dr <= 7; dr++)
        {
            for (int dc = -1; dc <= 7; dc++)
            {
                int r = row + dr;
                int c = col + dc;
                if (r < 0 || r >= size || c < 0 || c >= size)
                    continue;

                bool inOuter = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6;
                int dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                bool dark = inOuter && dist != 2;
                SetFunc(m, f, r, c, dark);
            }
        }
    }

    private static void DrawAlignment(bool[,] m, bool[,] f, int centerR, int centerC)
    {
        for (int dr = -2; dr <= 2; dr++)
        {
            for (int dc = -2; dc <= 2; dc++)
            {
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                SetFunc(m, f, centerR + dr, centerC + dc, dist != 1);
            }
        }
    }

    private static void SetFunc(bool[,] m, bool[,] f, int r, int c, bool dark)
    {
        m[r, c] = dark;
        f[r, c] = true;
    }

    private static void PlaceDataBits(bool[,] m, bool[,] f, byte[] codewords)
    {
        int size = m.GetLength(0);
        int bitIdx = 0;
        int totalBits = codewords.Length * 8;
        bool upward = true;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;

            for (int vert = 0; vert < size; vert++)
            {
                int r = upward ? size - 1 - vert : vert;
                for (int dx = 0; dx < 2; dx++)
                {
                    int c = right - dx;
                    if (f[r, c])
                        continue;

                    bool bit = false;
                    if (bitIdx < totalBits)
                    {
                        bit = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    m[r, c] = bit;
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(bool[,] m, bool[,] f, int mask)
    {
        int size = m.GetLength(0);
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (f[r, c])
                    continue;

                bool invert = mask switch
                {
                    0 => (r + c) % 2 == 0,
                    1 => r % 2 == 0,
                    2 => c % 3 == 0,
                    3 => (r + c) % 3 == 0,
                    4 => ((r / 2) + (c / 3)) % 2 == 0,
                    5 => ((r * c) % 2) + ((r * c) % 3) == 0,
                    6 => (((r * c) % 2) + ((r * c) % 3)) % 2 == 0,
                    7 => (((r + c) % 2) + ((r * c) % 3)) % 2 == 0,
                    _ => false
                };

                if (invert)
                    m[r, c] = !m[r, c];
            }
        }
    }

    private static void DrawFormatBits(bool[,] m, int mask)
    {
        // ECC Level M = 0b00
        int data = (0b00 << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);

        int bits = ((data << 10) | rem) ^ 0x5412;
        int size = m.GetLength(0);

        // Top-left format strip: bit 14 (MSB) at (8,0) .. bit 0 (LSB) at (0,8)
        for (int i = 0; i <= 5; i++)
            m[8, i] = GetBit(bits, 14 - i);
        m[8, 7] = GetBit(bits, 8);
        m[8, 8] = GetBit(bits, 7);
        m[7, 8] = GetBit(bits, 6);
        for (int i = 0; i <= 5; i++)
            m[5 - i, 8] = GetBit(bits, 5 - i);

        // Bottom-left strip: bit 14 at (size-1,8) .. bit 8 at (size-7,8)
        for (int i = 0; i <= 6; i++)
            m[size - 1 - i, 8] = GetBit(bits, 14 - i);

        // Top-right strip: bit 7 at (8,size-8) .. bit 0 at (8,size-1)
        for (int i = 0; i <= 7; i++)
            m[8, size - 8 + i] = GetBit(bits, 7 - i);
    }

    private static bool GetBit(int val, int idx) => ((val >> idx) & 1) != 0;

    private static int ComputePenalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int penalty = 0;

        // Rule 1: 5+ adjacent same-color modules in row/col
        for (int r = 0; r < size; r++)
        {
            int runRow = 1, runCol = 1;
            for (int c = 1; c < size; c++)
            {
                if (m[r, c] == m[r, c - 1])
                {
                    runRow++;
                    if (runRow == 5) penalty += 3;
                    else if (runRow > 5) penalty += 1;
                }
                else runRow = 1;

                if (m[c, r] == m[c - 1, r])
                {
                    runCol++;
                    if (runCol == 5) penalty += 3;
                    else if (runCol > 5) penalty += 1;
                }
                else runCol = 1;
            }
        }

        // Rule 2: 2x2 blocks of same color
        for (int r = 0; r < size - 1; r++)
            for (int c = 0; c < size - 1; c++)
                if (m[r, c] == m[r, c + 1] && m[r, c] == m[r + 1, c] && m[r, c] == m[r + 1, c + 1])
                    penalty += 3;

        // Rule 3: 1:1:3:1:1 finder-like patterns
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c <= size - 11; c++)
            {
                if (MatchesFinderLikeRow(m, r, c)) penalty += 40;
                if (MatchesFinderLikeCol(m, c, r)) penalty += 40;
            }
        }

        // Rule 4: Dark ratio balance
        int darkCount = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (m[r, c]) darkCount++;

        int total = size * size;
        int k = Math.Abs(darkCount * 20 - total * 10) / total;
        penalty += k * 10;

        return penalty;
    }

    private static bool MatchesFinderLikeRow(bool[,] m, int r, int c)
    {
        bool p1 = m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10];
        bool p2 = !m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10];
        return p1 || p2;
    }

    private static bool MatchesFinderLikeCol(bool[,] m, int r, int c)
    {
        bool p1 = m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c];
        bool p2 = !m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c];
        return p1 || p2;
    }

    private static void AppendBits(List<int> bits, int val, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            bits.Add((val >> i) & 1);
    }
}
